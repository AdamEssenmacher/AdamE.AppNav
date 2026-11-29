using System.ComponentModel;
using System.Runtime.CompilerServices;
using AdamE.AppNav.Diagnostics;
using AdamE.AppNav.Internal;
using AdamE.AppNav.Navigation;
using AdamE.AppNav.Plans;
using AdamE.AppNav.Presentation;
using AdamE.AppNav.State;
using AdamE.AppNav.Maui.AppLinks;
using Microsoft.Maui.Controls;

namespace AdamE.AppNav.Maui;

internal sealed class MauiNavigationPresenter :
    INavigationPresenter,
    IMauiPresentationState,
    IMauiRoutePresentationNavigator
{
    private static readonly ConditionalWeakTable<Window, WindowLifetime> WindowLifetimes = new();

    private readonly IMauiRoutePageFactory _pageFactory;
    private readonly IMauiBranchHostFactory _defaultBranchHostFactory = new MauiTabbedBranchHostFactory();
    private readonly IServiceProvider _services;
    private readonly MauiRoutePresentationOptions _presentationOptions;
    private readonly IMauiPresentationVerifier _presentationVerifier;
    private readonly IMauiNativeNavigationOperations _nativeOperations;
    private readonly IMauiPresentationOperationPolicy _presentationOperationPolicy;
    private readonly MauiExternalNavigationDispatcher? _externalNavigationDispatcher;
    private readonly NavigationDiagnostics _diagnostics;
    private readonly Dictionary<Page, IMauiBranchHost> _branchHostPages =
        new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Page, IMauiBranchHostFactory> _branchHostFactories =
        new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<IMauiBranchHost> _trackedBranchHosts =
        new(ReferenceEqualityComparer.Instance);
    private readonly IMauiMainThreadDispatcher _mainThreadDispatcher;
    private readonly ConditionalWeakTable<Page, MauiNativeTreeEpoch> _pageEpochs = new();
    private readonly ConditionalWeakTable<Window, MauiNativeTreeEpoch> _windowEpochs = new();
    private readonly ConditionalWeakTable<Page, ReleasedPageMarker> _releasedPages = new();
    private readonly Lock _releaseGate = new();
    private readonly SemaphoreSlim _presentationOperationLock = new(1, 1);
    private readonly OperationShutdown _shutdown;
    private readonly CancellationTokenSource _shutdownCancellation = new();
    private readonly TaskCompletionSource<bool> _shutdownCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private NavigationState _lastState = NavigationState.Empty;
    // The router state this presenter's next reconciliation is based on. Unlike _lastState it never includes
    // folded native changes the router has not been asked to commit yet.
    private NavigationState _routerState = NavigationState.Empty;
    private Window? _attachedWindow;
    private string? _attachedWindowId;
    private Task _windowCleanup = Task.CompletedTask;
    private string _lifecycleOperationId = CreateOperationId();
    private string? _activeOperationId;
    private NavigationPresentationContext? _activeNavigationPresentationContext;
    private NavigationPresentationContext? _lastNavigationPresentationContext;
    private bool _suppressReconciliation;
    private MauiNativeTreeEpoch _nativeTreeEpoch = new();
    private MauiPresentationConsistencyException? _consistencyFailure;
    private MauiPresentationTransaction? _activeTransaction;
    private MauiPresentationOperationScope? _activePresentationOperation;

    public MauiNavigationPresenter(
        IMauiRoutePageFactory pageFactory,
        MauiExternalNavigationDispatcher? externalNavigationDispatcher = null,
        NavigationDiagnostics? diagnostics = null,
        MauiRoutePresentationOptions? presentationOptions = null,
        IMauiPresentationVerifier? presentationVerifier = null,
        IMauiNativeNavigationOperations? nativeOperations = null,
        IMauiPresentationOperationPolicy? presentationOperationPolicy = null,
        IServiceProvider? services = null,
        IMauiMainThreadDispatcher? mainThreadDispatcher = null)
    {
        _pageFactory = pageFactory ?? throw new ArgumentNullException(nameof(pageFactory));
        _services = services ?? EmptyServiceProvider.Instance;
        _presentationOptions = presentationOptions ?? new MauiRoutePresentationOptions();
        _presentationVerifier = presentationVerifier ?? MauiPresentationVerifier.Instance;
        _nativeOperations = new GuardedMauiNativeNavigationOperations(
            nativeOperations ?? MauiNativeNavigationOperations.Instance,
            CanMutatePage,
            CanMutateWindow);
        _presentationOperationPolicy = presentationOperationPolicy ?? new DefaultMauiPresentationOperationPolicy();
        _externalNavigationDispatcher = externalNavigationDispatcher;
        _diagnostics = diagnostics ?? NavigationDiagnostics.None;
        _mainThreadDispatcher = mainThreadDispatcher ?? MauiMainThreadDispatcher.Instance;
        _shutdown = new OperationShutdown(
            _shutdownCancellation,
            QueueFinalCleanup,
            "MAUI presenter operation admission count became negative.");
    }

    private Dictionary<NavigationPage, string> _navigationPageStackIds =>
        _nativeTreeEpoch.NavigationPageStackIds;

    private Dictionary<NavigationPage, IReadOnlyList<Page>> _navigationPageKnownPages =>
        _nativeTreeEpoch.NavigationPageKnownPages;

    private Dictionary<NavigationPage, SuppressedNavigationPop> _suppressedNavigationPops =>
        _nativeTreeEpoch.SuppressedNavigationPops;

    private HashSet<TabbedPage> _trackedTabbedPages => _nativeTreeEpoch.TrackedTabbedPages;

    private HashSet<MauiBranchFlyoutPage> _trackedFlyoutPages => _nativeTreeEpoch.TrackedFlyoutPages;

    private HashSet<Page> _trackedModalPages => _nativeTreeEpoch.TrackedModalPages;

    private Dictionary<IMauiBranchHost, string> _pendingBranchHostSelections =>
        _nativeTreeEpoch.PendingBranchHostSelections;

    private bool _suppressedNavigationPopDrainQueued
    {
        get => _nativeTreeEpoch.SuppressedNavigationPopDrainQueued;
        set => _nativeTreeEpoch.SuppressedNavigationPopDrainQueued = value;
    }

    private bool _hostBackReconciliationPending
    {
        get => _nativeTreeEpoch.HostBackReconciliationPending;
        set => _nativeTreeEpoch.HostBackReconciliationPending = value;
    }

    private bool _branchHostSelectionDrainQueued
    {
        get => _nativeTreeEpoch.BranchHostSelectionDrainQueued;
        set => _nativeTreeEpoch.BranchHostSelectionDrainQueued = value;
    }

    private AppRoute? _pendingHostBackRoute
    {
        get => _nativeTreeEpoch.PendingHostBackRoute;
        set => _nativeTreeEpoch.PendingHostBackRoute = value;
    }

    private HashSet<Page> _pendingModalDismissals => _nativeTreeEpoch.PendingModalDismissals;

    private bool _modalDismissalReconciliationPending
    {
        get => _nativeTreeEpoch.ModalDismissalReconciliationPending;
        set => _nativeTreeEpoch.ModalDismissalReconciliationPending = value;
    }

    public event EventHandler<NavigationReconciliationRequestedEventArgs>? ReconciliationRequested;

    public event EventHandler<Page?>? RootPageChanged;

    public Page? CurrentPage { get; private set; }

    public Window? AttachedWindow => _attachedWindow;

    public string? AttachedWindowId => _attachedWindowId;

    public bool IsAwaitingReplacement(string windowId) =>
        !_nativeTreeEpoch.IsOpen && _lastState.FindWindow(windowId) is not null;

    public bool ObserveWindowAndCheckForRecreation(Window window) =>
        WindowLifetimes.GetValue(window, static candidate => new WindowLifetime(candidate)).IsWaitingForRecreation;

    public Page? RootPage => CurrentPage;

    public Page? GetTopPresentedPage()
    {
        return ResolveTopPresentedPage(CurrentPage);
    }

    public bool IsModalPresented(Page page)
    {
        ArgumentNullException.ThrowIfNull(page);

        return CurrentPage?.Navigation.ModalStack.Any(candidate => ReferenceEquals(candidate, page)) == true ||
               _attachedWindow?.Page?.Navigation.ModalStack.Any(candidate => ReferenceEquals(candidate, page)) == true;
    }

    public async ValueTask PushAsync<TPage>(
        string key,
        MauiRoutePresentationPageOptions? options = null,
        CancellationToken cancellationToken = default)
        where TPage : Page
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        options ??= new MauiRoutePresentationPageOptions();
        await RunAdmittedAsync(
            operationCancellation => _mainThreadDispatcher.InvokeAsync(
                () => PushPresentationPageOnMainThreadAsync(typeof(TPage), key, options, operationCancellation)),
            cancellationToken,
            bindToNativeEpoch: true).ConfigureAwait(false);
    }

    public async ValueTask<bool> PopAsync(
        bool animated = true,
        CancellationToken cancellationToken = default)
    {
        var popped = false;
        await RunAdmittedAsync(
            async operationCancellation =>
            {
                popped = await _mainThreadDispatcher.InvokeAsync(
                    () => PopPresentationPageOnMainThreadAsync(animated, operationCancellation)).ConfigureAwait(false);
            },
            cancellationToken,
            bindToNativeEpoch: true).ConfigureAwait(false);
        return popped;
    }

    internal Task StartShutdown()
    {
        _shutdown.Start();
        return _shutdownCompletion.Task;
    }

    private void QueueFinalCleanup()
    {
        _ = Task.Run(FinalizeShutdownAsync, CancellationToken.None);
    }

    private async Task FinalizeShutdownAsync()
    {
        MauiNativeTreeEpochClosure? epochClosure = null;
        var canReleasePages = false;
        try
        {
            Task windowRelease = Task.CompletedTask;
            do
            {
                await windowRelease.ConfigureAwait(false);
                await _mainThreadDispatcher.InvokeAsync(async () =>
                {
                    windowRelease = WaitForShutdownWindowRelease();
                    if (!windowRelease.IsCompleted)
                        return;

                    canReleasePages = true;
                    await FinalizeShutdownOnMainThreadAsync();
                }).ConfigureAwait(false);
            }
            while (!canReleasePages);

            epochClosure = _nativeTreeEpoch.Close();
        }
        catch (Exception ex)
        {
            WritePageReleaseFailure(null, ex);
            if (canReleasePages || _attachedWindow is null)
                await ReleaseOutstandingPagesAsync();
        }
        finally
        {
            // Destruction can start asynchronous host disposal while shutdown waits for the window to release its root.
            await _windowCleanup.ConfigureAwait(false);
            epochClosure ??= _nativeTreeEpoch.Close();
            await epochClosure.CompleteAsync().ConfigureAwait(false);
            _presentationOperationLock.Dispose();
            _shutdownCancellation.Dispose();
            _diagnostics.Write(
                NavigationDiagnosticEventKind.PresentationPresenterDisposed,
                LifecycleOperationId(),
                "MAUI navigation presenter was disposed.");
            _shutdownCompletion.TrySetResult(true);
        }
    }

    private Task WaitForShutdownWindowRelease()
    {
        _suppressReconciliation = true;
        _externalNavigationDispatcher?.SetForegrounded(false);

        Window? window = _attachedWindow;
        if (window is null || !WindowHasPresenterPage(window))
            return Task.CompletedTask;

        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Keep the host and factory-owned leases alive while a live window still owns the tree.
        window.PropertyChanged += OnWindowPropertyChanged;
        window.Destroying += OnWindowDestroying;
        try
        {
            SetAttachedWindowPage(null);
            if (!released.Task.IsCompleted && WindowHasPresenterPage(window))
                throw new InvalidOperationException("The MAUI window retained its page during presenter shutdown.");
        }
        catch (Exception ex)
        {
            WritePageReleaseFailure(null, ex);
        }

        // The setter can throw after updating the root. Check ownership even on that path.
        if (!WindowHasPresenterPage(window))
            CompleteRelease();

        return released.Task;

        void OnWindowPropertyChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(Window.Page) && !WindowHasPresenterPage(window))
                CompleteRelease();
        }

        void OnWindowDestroying(object? sender, EventArgs args) => CompleteRelease();

        void CompleteRelease()
        {
            window.PropertyChanged -= OnWindowPropertyChanged;
            window.Destroying -= OnWindowDestroying;
            released.TrySetResult();
        }
    }

    private bool WindowHasPresenterPage(Window window) =>
        window.Page is Page page && (ReferenceEquals(page, CurrentPage) || CanMutatePage(page));

    private async Task FinalizeShutdownOnMainThreadAsync()
    {
        try
        {
            await FinalizeShutdownOnMainThreadCoreAsync();
        }
        finally
        {
            await ReleaseOutstandingPagesAsync();
        }
    }

    private async Task FinalizeShutdownOnMainThreadCoreAsync()
    {
        _activeOperationId = null;

        Page? currentPage = CurrentPage;
        var detachedCandidates = new HashSet<Page>(ReferenceEqualityComparer.Instance);
        detachedCandidates.UnionWith(_trackedModalPages);
        foreach (IReadOnlyList<Page> knownPages in _navigationPageKnownPages.Values)
            detachedCandidates.UnionWith(knownPages);
        foreach (SuppressedNavigationPop pendingPop in _suppressedNavigationPops.Values)
            detachedCandidates.UnionWith(pendingPop.KnownPages);
        CurrentPage = null;

        InvokeRootPageChanged(null);
        if (currentPage is not null)
            await ReleaseAndDiagnoseAsync(currentPage);
        foreach (Page detachedPage in detachedCandidates)
            await ReleaseAndDiagnoseAsync(detachedPage);

        foreach (NavigationPage navigationPage in _navigationPageStackIds.Keys.ToArray())
            UntrackNavigationPage(navigationPage);
        foreach (IMauiBranchHost host in new HashSet<IMauiBranchHost>(
                     _branchHostPages.Values,
                     ReferenceEqualityComparer.Instance).ToArray())
        {
            UntrackBranchHost(host);
            try
            {
                await host.DisposeAsync();
            }
            catch (Exception ex)
            {
                WritePageReleaseFailure(host.Page, ex);
            }
        }
        foreach (Page modalPage in _trackedModalPages.ToArray())
            UntrackModalPage(modalPage);

        if (_attachedWindow is not null)
            UnsubscribeWindowLifecycle(_attachedWindow);

        _attachedWindow = null;
        _attachedWindowId = null;
        _navigationPageStackIds.Clear();
        _navigationPageKnownPages.Clear();
        _suppressedNavigationPops.Clear();
        _pendingBranchHostSelections.Clear();
        _branchHostSelectionDrainQueued = false;
        _hostBackReconciliationPending = false;
        _pendingHostBackRoute = null;
        _pendingModalDismissals.Clear();
        _modalDismissalReconciliationPending = false;
        _branchHostPages.Clear();
        _branchHostFactories.Clear();
        _trackedBranchHosts.Clear();
        _trackedModalPages.Clear();
        _lastState = NavigationState.Empty;
    }

    // Router disposal waits for every entry lease, so no page the factory built may keep holding one: not one a failed
    // recovery left untracked, and not one this shutdown's own cleanup failed to reach.
    private async Task ReleaseOutstandingPagesAsync()
    {
        try
        {
            await _pageFactory.ReleaseOutstandingPagesAsync();
        }
        catch (Exception ex)
        {
            WritePageReleaseFailure(null, ex);
        }
    }

    public async ValueTask AttachWindowAsync(
        Window window,
        string windowId = "main",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentException.ThrowIfNullOrWhiteSpace(windowId);

        await RunSerializedWindowMutationAsync(
            () => AttachWindowOnMainThreadAsync(window, windowId, cancellationToken),
            cancellationToken);
    }

    public async ValueTask DetachWindowAsync(
        Window window,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(window);

        await RunSerializedWindowMutationAsync(
            () =>
            {
                DetachWindowOnMainThread(window);
                return Task.CompletedTask;
            },
            cancellationToken);
    }

    private async Task AttachWindowOnMainThreadAsync(Window window, string windowId, CancellationToken cancellationToken)
    {
        bool waitingForRecreation = ObserveWindowAndCheckForRecreation(window);
        WindowNode? presentedWindow = _lastState.ActiveWindow;
        if (presentedWindow is not null &&
            !StringComparer.Ordinal.Equals(presentedWindow.Id, windowId))
        {
            throw new AppNavigationConfigurationException(
                $"Presented navigation state window id '{presentedWindow.Id}' does not match the MAUI window id '{windowId}'.");
        }

        if (waitingForRecreation)
            throw new InvalidOperationException("Wait for the MAUI window to be created again before attaching it.");

        if (_windowEpochs.TryGetValue(window, out var previousEpoch) && !previousEpoch.IsOpen)
        {
            if (_nativeTreeEpoch.IsOpen)
                throw new InvalidOperationException("A recreated MAUI window cannot replace an active native tree.");

            ForgetWindow(window);
        }

        if (!_nativeTreeEpoch.IsOpen)
        {
            _nativeTreeEpoch = new MauiNativeTreeEpoch();
            RegisterWindow(window);
            _attachedWindow = window;
            _attachedWindowId = windowId;
            SubscribeWindowLifecycle(window);
            bool previousSuppression = _suppressReconciliation;
            _suppressReconciliation = true;
            try
            {
                using var build = CancellationTokenSource.CreateLinkedTokenSource(
                    _nativeTreeEpoch.CancellationToken, cancellationToken, _shutdownCancellation.Token);
                if (presentedWindow is not null)
                    await RebuildStateFromScratchAsync(_lastState, CreateOperationId(), build.Token);
                build.Token.ThrowIfCancellationRequested();
            }
            catch
            {
                if (ReferenceEquals(window, _attachedWindow))
                {
                    // A failed build leaves this live window eligible for another attachment.
                    ForgetWindow(window);
                    SuspendWindow(window);
                }
                throw;
            }
            finally
            {
                _suppressReconciliation = previousSuppression;
            }
            _externalNavigationDispatcher?.SetForegrounded(true);
            _externalNavigationDispatcher?.MarkReady();
            return;
        }

        Window? previousWindow = _attachedWindow;
        RegisterWindow(window);
        try
        {
            TransferCurrentPage(previousWindow, window);
        }
        catch
        {
            if (!ReferenceEquals(previousWindow, window))
                ForgetWindow(window);
            throw;
        }

        if (previousWindow is not null && !ReferenceEquals(previousWindow, window))
        {
            UnsubscribeWindowLifecycle(previousWindow);
            ForgetWindow(previousWindow);
        }

        bool alreadyAttached = ReferenceEquals(previousWindow, window);
        _attachedWindow = window;
        _attachedWindowId = windowId;
        if (!alreadyAttached)
            SubscribeWindowLifecycle(window);

        _externalNavigationDispatcher?.SetForegrounded(true);
        _externalNavigationDispatcher?.MarkReady();
    }

    private void DetachWindowOnMainThread(Window window)
    {
        if (ReferenceEquals(_attachedWindow, window))
        {
            TransferCurrentPage(window, null);
            UnsubscribeWindowLifecycle(window);
            _externalNavigationDispatcher?.SetForegrounded(false);
            _attachedWindow = null;
            _attachedWindowId = null;
            ForgetWindow(window);
        }
    }

    private ValueTask RunSerializedWindowMutationAsync(
        Func<Task> mutation,
        CancellationToken cancellationToken)
    {
        return RunAdmittedAsync(
            operationCancellation => InvokeOnMainThreadPreservingExecutionContextAsync(() =>
            {
                operationCancellation.ThrowIfCancellationRequested();
                return mutation();
            }),
            cancellationToken,
            bindToNativeEpoch: false);
    }

    private void TransferCurrentPage(Window? sourceWindow, Window? destinationWindow)
    {
        if (ReferenceEquals(sourceWindow, destinationWindow))
            sourceWindow = null;

        Page? currentPage = CurrentPage;
        if (currentPage is null)
            return;

        Page? sourcePage = sourceWindow?.Page;
        Page? destinationPage = destinationWindow?.Page;
        bool clearSource = sourceWindow is not null && ReferenceEquals(sourcePage, currentPage);
        bool assignDestination = destinationWindow is not null && !ReferenceEquals(destinationPage, currentPage);
        if (!clearSource && !assignDestination)
            return;

        try
        {
            if (clearSource)
                _nativeOperations.SetWindowPage(sourceWindow!, null);
            if (assignDestination)
                _nativeOperations.SetWindowPage(destinationWindow!, currentPage);
        }
        catch (Exception transferException)
        {
            var rollbackFailures = new List<Exception>();
            if (destinationWindow is not null && !ReferenceEquals(destinationWindow.Page, destinationPage))
            {
                try
                {
                    _nativeOperations.SetWindowPage(destinationWindow, destinationPage);
                }
                catch (Exception rollbackException)
                {
                    rollbackFailures.Add(rollbackException);
                }
            }

            if (sourceWindow is not null && !ReferenceEquals(sourceWindow.Page, sourcePage))
            {
                try
                {
                    _nativeOperations.SetWindowPage(sourceWindow, sourcePage);
                }
                catch (Exception rollbackException)
                {
                    rollbackFailures.Add(rollbackException);
                }
            }

            if (rollbackFailures.Count == 0)
                throw;

            var failures = new List<Exception>(rollbackFailures.Count + 1) { transferException };
            failures.AddRange(rollbackFailures);
            var consistencyException = new MauiPresentationConsistencyException(
                "The MAUI presenter could not restore window page ownership after an attachment failure.",
                new AggregateException("Window page transfer and rollback failed.", failures));
            lock (_shutdown.Gate)
            {
                _consistencyFailure ??= consistencyException;
                consistencyException = _consistencyFailure;
            }

            throw consistencyException;
        }
    }

    private void SubscribeWindowLifecycle(Window window)
    {
        window.Activated += HandleWindowActivated;
        window.Deactivated += HandleWindowDeactivated;
        window.Stopped += HandleWindowStopped;
        window.Resumed += HandleWindowResumed;
        window.Destroying += HandleWindowDestroying;
        window.ModalPopped += HandleWindowModalPopped;
    }

    private void UnsubscribeWindowLifecycle(Window window)
    {
        window.Activated -= HandleWindowActivated;
        window.Deactivated -= HandleWindowDeactivated;
        window.Stopped -= HandleWindowStopped;
        window.Resumed -= HandleWindowResumed;
        window.Destroying -= HandleWindowDestroying;
        window.ModalPopped -= HandleWindowModalPopped;
    }

    private void HandleWindowActivated(object? sender, EventArgs e)
    {
        _externalNavigationDispatcher?.SetForegrounded(true);
    }

    private void HandleWindowDeactivated(object? sender, EventArgs e)
    {
        _externalNavigationDispatcher?.SetForegrounded(false);
    }

    private void HandleWindowStopped(object? sender, EventArgs e)
    {
        _externalNavigationDispatcher?.SetForegrounded(false);
    }

    private void HandleWindowResumed(object? sender, EventArgs e)
    {
        _externalNavigationDispatcher?.SetForegrounded(true);
    }

    private void HandleWindowDestroying(object? sender, EventArgs e)
    {
        if (sender is Window window && ReferenceEquals(window, _attachedWindow))
            SuspendWindow(window);
    }

    private void HandleWindowModalPopped(object? sender, ModalPoppedEventArgs e)
    {
        if (ReferenceEquals(sender, _attachedWindow) && _pendingModalDismissals.Contains(e.Modal))
            ScheduleModalDismissalReconciliation(e.Modal);
    }

    private void SuspendWindow(Window window)
    {
        var closure = _nativeTreeEpoch.Close();
        UnsubscribeWindowLifecycle(window);
        _attachedWindow = null;
        _attachedWindowId = null;
        CurrentPage = null;
        _externalNavigationDispatcher?.SetForegrounded(false);
        foreach (var navigation in _navigationPageStackIds.Keys.ToArray())
            UntrackNavigationPage(navigation);
        foreach (var modal in _trackedModalPages.ToArray())
            UntrackModalPage(modal);
        var hosts = new HashSet<IMauiBranchHost>(_branchHostPages.Values, ReferenceEqualityComparer.Instance);
        foreach (var host in hosts)
            UntrackBranchHost(host);
        _branchHostPages.Clear();
        _branchHostFactories.Clear();
        _suppressedNavigationPops.Clear();
        _pendingBranchHostSelections.Clear();
        _hostBackReconciliationPending = false;
        _pendingHostBackRoute = null;
        _pendingModalDismissals.Clear();
        _modalDismissalReconciliationPending = false;
        var cleanup = new List<Task> { _windowCleanup, ObserveWindowCleanupAsync(_pageFactory.AbandonOutstandingPagesAsync) };
        foreach (var host in hosts)
            cleanup.Add(ObserveWindowCleanupAsync(host.DisposeAsync));
        var cancellation = closure.CompleteAsync();
        cleanup.Add(ObserveWindowCleanupAsync(() => new ValueTask(cancellation)));
        _windowCleanup = Task.WhenAll(cleanup);
        InvokeRootPageChanged(null);
    }

    private async Task ObserveWindowCleanupAsync(Func<ValueTask> cleanup)
    {
        try
        {
            await cleanup();
        }
        catch (Exception ex)
        {
            WritePageReleaseFailure(null, ex);
        }
    }

    public async ValueTask ApplyAsync(
        NavigationPlan plan,
        NavigationPresentationContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(context);
        await RunAdmittedAsync(
            operationCancellation => InvokeOnMainThreadPreservingExecutionContextAsync(
                () => ApplyOnMainThreadAsync(plan, context, operationCancellation)),
            cancellationToken,
            bindToNativeEpoch: false).ConfigureAwait(false);
    }

    private async ValueTask RunAdmittedAsync(
        Func<CancellationToken, Task> operation,
        CancellationToken cancellationToken,
        bool bindToNativeEpoch)
    {
        BeginOperation();
        var lockTaken = false;
        CancellationTokenSource? linkedCancellation = null;
        try
        {
            CancellationToken operationCancellation = bindToNativeEpoch
                ? CreateNativeOperationCancellation(cancellationToken, out linkedCancellation)
                : CreateHostOperationCancellation(cancellationToken, out linkedCancellation);
            await _presentationOperationLock.WaitAsync(operationCancellation).ConfigureAwait(false);
            lockTaken = true;
            await operation(operationCancellation).ConfigureAwait(false);
        }
        finally
        {
            if (lockTaken)
                _presentationOperationLock.Release();

            linkedCancellation?.Dispose();
            _shutdown.EndOperation();
        }
    }

    private Task InvokeOnMainThreadPreservingExecutionContextAsync(Func<Task> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (_mainThreadDispatcher.IsMainThread)
            return callback();

        // The router's reentrancy guard must flow with presentation across the thread hop.
        ExecutionContext executionContext = ExecutionContext.Capture() ??
            throw new InvalidOperationException(
                "MAUI presentation cannot switch to the main thread while execution-context flow is suppressed.");

        return _mainThreadDispatcher.InvokeAsync(() =>
        {
            Task? callbackTask = null;
            ExecutionContext.Run(executionContext, _ => callbackTask = callback(), null);
            return callbackTask ?? throw new InvalidOperationException(
                "The main-thread presentation callback did not return a task.");
        });
    }

    private async Task ApplyOnMainThreadAsync(
        NavigationPlan plan,
        NavigationPresentationContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidatePlanForMaui(plan);
        MauiNativeTreeEpoch epoch = _nativeTreeEpoch;
        if (!epoch.IsOpen)
        {
            CommitWithoutNativePresentation(plan.TargetState, context);
            return;
        }
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, epoch.CancellationToken);
        CancellationToken nativeCancellation = operation.Token;
        bool previousSuppressReconciliation = _suppressReconciliation;
        _suppressReconciliation = true;
        _activeOperationId = context.OperationId;
        _activeNavigationPresentationContext = context;
        // A reconcile plan applies a target this presenter already published as its base.
        if (plan.Kind != NavigationPlanKind.Reconcile)
            _routerState = context.CurrentState;
        var transaction = new MauiPresentationTransaction(this);
        _activeTransaction = transaction;
        MauiPresentationOperationCandidate? operationCandidate =
            MauiPresentationOperationSelector.Select(_lastState, plan);
        _activePresentationOperation = operationCandidate is null
            ? null
            : new MauiPresentationOperationScope(
                _presentationOperationPolicy,
                plan,
                context,
                operationCandidate);
        NavigationState targetState = plan.TargetState;
        bool modalDismissalChangedState = false;
        try
        {
            WindowNode? window = targetState.ActiveWindow;
            if (window is null || (window.Root is null && window.Modals.Count == 0))
            {
                await SetCurrentPageAsync(null);
            }
            else
            {
                Page nextRoot = window.Root is null
                    ? CreateOrReuseEmptyRootHost(CurrentPage)
                    : await MaterializeNodeAsync(
                        window.Root,
                        CurrentPage,
                        context.OperationId,
                        isNavigationTarget: window.Modals.Count == 0,
                        nativeCancellation,
                        placement: MauiBranchHostPlacement.WindowRoot);

                await SetCurrentPageAsync(nextRoot);
                // A modal the user dismissed while the root was being built must not be presented again.
                SuppressedModalDismissalFold dismissalFold = await FoldSuppressedModalDismissalsAsync(
                    targetState,
                    transaction,
                    context.OperationId,
                    restoreNativeModals: false,
                    nativeCancellation);
                targetState = dismissalFold.EffectiveState;
                modalDismissalChangedState = dismissalFold.LogicalStateChanged;
                await ApplyModalsAsync(
                    nextRoot,
                    targetState.ActiveWindow?.Modals ?? [],
                    context.OperationId,
                    nativeCancellation);
            }

            CheckNativeTree();
            SuppressedNativeChangeFold nativeFold = await FoldSuppressedNativeChangesAsync(
                targetState,
                transaction,
                context.OperationId,
                restoreNativeModals: true,
                nativeCancellation);
            CheckNativeTree();
            VerifyPresentation(nativeFold.EffectiveState, context.OperationId);
            _lastState = nativeFold.EffectiveState;
            _activeTransaction = null;
            await transaction.CommitAsync();
            _lastNavigationPresentationContext = context;
            if (plan.Kind != NavigationPlanKind.Reconcile)
                _routerState = plan.TargetState;
            MarkSuppressedNativeChangesPending(nativeFold, modalDismissalChangedState);
        }
        catch (Exception presentationException)
        {
            // Hooks can report cancellation with a derived token or with no token.
            // Check whether native presentation was canceled instead of comparing exception tokens.
            bool interruptedByWindowDestruction = ReferenceEquals(_activeTransaction, transaction) &&
                !epoch.IsOpen &&
                (presentationException is MauiNativeTreeInvalidatedException ||
                 presentationException is OperationCanceledException && nativeCancellation.IsCancellationRequested);
            _activeTransaction = null;
            _activePresentationOperation = null;
            try
            {
                await RollbackOrRecoverAsync(transaction, context.OperationId, presentationException);
            }
            finally
            {
                DiscardSuppressedNativeChanges();
            }

            if (!interruptedByWindowDestruction)
                throw;

            // Window destruction abandons the native transaction. Caller cancellation and
            // shutdown can still win while its branch-host updates are being disposed.
            cancellationToken.ThrowIfCancellationRequested();
            _shutdownCancellation.Token.ThrowIfCancellationRequested();
            CommitWithoutNativePresentation(plan.TargetState, context);
        }
        finally
        {
            _activePresentationOperation = null;
            _activeOperationId = null;
            _activeNavigationPresentationContext = null;
            _suppressReconciliation = previousSuppressReconciliation;
            if (!previousSuppressReconciliation)
                ScheduleSuppressedNativeChangeDrain();
        }

        void CheckNativeTree()
        {
            if (!epoch.IsOpen)
                throw new MauiNativeTreeInvalidatedException();

            nativeCancellation.ThrowIfCancellationRequested();
        }
    }

    private void CommitWithoutNativePresentation(NavigationState state, NavigationPresentationContext context)
    {
        foreach (string entryId in CreateRouteEntryMap(state).Keys)
            _pageFactory.PrepareEntry(entryId);
        _lastState = _routerState = state;
        _lastNavigationPresentationContext = context;
    }

    private void ValidatePlanForMaui(NavigationPlan plan)
    {
        NavigationState state = plan.TargetState;
        if (state.Windows.Count > 1)
        {
            throw new NotSupportedException(
                "The MAUI presenter supports one window per navigation plan. Multi-window state remains available to other adapters.");
        }

        WindowNode? targetWindow = state.ActiveWindow;
        if (state.ActiveWindowId is not null && targetWindow is null)
        {
            throw new AppNavigationConfigurationException(
                $"Navigation plan active window id '{state.ActiveWindowId}' does not reference an existing window.");
        }

        if (_attachedWindowId is not null && targetWindow is null)
        {
            throw new AppNavigationConfigurationException(
                $"Navigation plan must contain the attached MAUI window id '{_attachedWindowId}'.");
        }

        if (_attachedWindowId is not null && targetWindow is not null &&
            !StringComparer.Ordinal.Equals(_attachedWindowId, targetWindow.Id))
        {
            throw new AppNavigationConfigurationException(
                $"Navigation plan window id '{targetWindow.Id}' does not match the attached MAUI window id '{_attachedWindowId}'.");
        }

        if (targetWindow?.Root is not null)
        {
            ValidateMauiNode(targetWindow.Root, "window root", MauiBranchHostPlacement.WindowRoot);
        }

        if (targetWindow is not null)
        {
            foreach (ModalNode modal in targetWindow.Modals)
            {
                ValidateMauiNode(modal, "window modal", MauiBranchHostPlacement.ModalContent);
            }
        }
    }

    private void ValidateMauiNode(
        NavigationNode node,
        string path,
        MauiBranchHostPlacement placement)
    {
        switch (node)
        {
            case StackNode:
                return;
            case BranchHostNode branchHost:
                if (_presentationOptions.TryGetBranchHost(branchHost.Id, out MauiBranchHostRegistration? registration) &&
                    (registration.Factory.SupportedPlacements & placement) == 0)
                {
                    throw new NotSupportedException(
                        $"MAUI branch host '{branchHost.Id}' does not support placement '{placement}'; found at {path}.");
                }

                foreach (NavigationBranch branch in branchHost.Branches)
                {
                    ValidateMauiNode(
                        branch.Content,
                        $"{path} branch '{branch.Id}'",
                        MauiBranchHostPlacement.Nested);
                }

                return;
            case ModalNode modal:
                if (modal.Content is not null)
                {
                    ValidateMauiNode(modal.Content, $"{path} content", MauiBranchHostPlacement.ModalContent);
                }

                return;
            case SplitNode split:
                throw new NotSupportedException(
                    $"The MAUI presenter does not support split nodes yet; found split '{split.Id}' at {path}.");
            default:
                throw new NotSupportedException(
                    $"The MAUI presenter does not support navigation node type '{node.GetType().FullName}' at {path}.");
        }
    }

    private async Task RollbackOrRecoverAsync(
        MauiPresentationTransaction transaction,
        string operationId,
        Exception presentationException)
    {
        if (!_nativeTreeEpoch.IsOpen)
        {
            await transaction.DisposeBranchHostUpdatesAsync();
            return;
        }

        _diagnostics.Write(
            NavigationDiagnosticEventKind.PresentationRollbackStarted,
            operationId,
            "Presentation rollback started.");

        try
        {
            await transaction.RollbackAsync();
            MarkSuppressedNativeChangesPending(transaction.RollbackChanges, modalDismissalChangedState: false);
            _diagnostics.Write(
                NavigationDiagnosticEventKind.PresentationRollbackCompleted,
                operationId,
                "Presentation rollback completed.");
        }
        catch (Exception rollbackException)
        {
            _diagnostics.WriteFailure(
                NavigationDiagnosticEventKind.PresentationRollbackFailed,
                operationId,
                "Presentation rollback failed.",
                rollbackException,
                includeExceptionMessage: true);

            if (_shutdown.HasStarted || !_nativeTreeEpoch.IsOpen)
                return;

            try
            {
                DiscardSuppressedNativeChanges();
                // Retry any remaining modal pops on the replacement root before rebuilding detaches it.
                await transaction.DismissModalsOnReplacementRootAsync();
                await RebuildStateFromScratchAsync(
                    transaction.RollbackChanges.EffectiveState,
                    operationId,
                    _nativeTreeEpoch.CancellationToken,
                    transaction.WindowPageForEmptyRecovery);
                await transaction.ReleaseAllNonLivePagesAsync();
                MarkSuppressedNativeChangesPending(transaction.RollbackChanges, modalDismissalChangedState: false);
            }
            catch (Exception) when (!_nativeTreeEpoch.IsOpen)
            {
                return;
            }
            catch (Exception recoveryException)
            {
                var aggregate = new AggregateException(
                    "Presentation, rollback, and full-state recovery all failed.",
                    presentationException,
                    rollbackException,
                    recoveryException);
                var consistencyException = new MauiPresentationConsistencyException(
                    "The MAUI presenter could not restore a consistent navigation state.",
                    aggregate);
                lock (_shutdown.Gate)
                {
                    _consistencyFailure = consistencyException;
                }

                throw consistencyException;
            }
        }
    }

    private async Task PushPresentationPageOnMainThreadAsync(
        Type pageType,
        string key,
        MauiRoutePresentationPageOptions options,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var navigationPage = ResolveTopNavigationPage(CurrentPage);
        if (navigationPage is null || !_navigationPageStackIds.ContainsKey(navigationPage))
        {
            throw new InvalidOperationException(
                "The current route is not hosted by a router-owned NavigationPage and cannot own presentation pages.");
        }

        var projection = RequireValidProjection(navigationPage.Navigation.NavigationStack);
        if (projection.Segments.Count == 0)
        {
            throw new InvalidOperationException("The current native navigation stack has no logical route page.");
        }

        var owner = projection.Segments[^1];
        var topPage = navigationPage.Navigation.NavigationStack[^1];
        var topKey = MauiPresentationMetadata.GetPresentationPageKey(topPage);
        if (StringComparer.Ordinal.Equals(topKey, key))
        {
            return;
        }

        if (owner.PresentationPages.Any(page =>
                StringComparer.Ordinal.Equals(MauiPresentationMetadata.GetPresentationPageKey(page), key)))
        {
            throw new InvalidOperationException(
                $"Presentation key '{key}' already exists below the top of route entry '{owner.RouteEntryId}'.");
        }

        Page[] previousStack = navigationPage.Navigation.NavigationStack.ToArray();
        var transaction = new MauiPresentationTransaction(this);
        string operationId = CreateOperationId();
        bool previousSuppressReconciliation = _suppressReconciliation;
        string? previousOperationId = _activeOperationId;
        _suppressReconciliation = true;
        _activeOperationId = operationId;
        _activeTransaction = transaction;
        try
        {
            var page = await _pageFactory.CreatePresentationPageAsync(
                pageType,
                owner.RoutePage,
                options.InheritBindingContext,
                cancellationToken);
            if (MauiNavigationContainer.IsContainer(page, branchHosts: null))
            {
                await _pageFactory.ReleasePresentationPageAsync(page);
                throw new InvalidOperationException(
                    $"Route-owned presentation page '{page.GetType().FullName}' cannot be a navigation container.");
            }

            if (page.Parent is not null)
            {
                await _pageFactory.ReleasePresentationPageAsync(page);
                throw new InvalidOperationException(
                    $"Route-owned presentation page '{page.GetType().FullName}' is already attached to a visual tree.");
            }

            RegisterPage(page);
            SetPresentationOwnerRouteEntryId(page, owner.RouteEntryId);
            SetPresentationPageKey(page, key);
            transaction.TrackCreated(page);
            WritePageLifecycle(
                NavigationDiagnosticEventKind.PresentationPageCreated,
                page,
                "Route-owned presentation page was created.");

            cancellationToken.ThrowIfCancellationRequested();
            await _nativeOperations.PushAsync(navigationPage, page, options.Animated);
            cancellationToken.ThrowIfCancellationRequested();
            SuppressedNativeChangeFold nativeFold = await FoldSuppressedNativeChangesAsync(
                _lastState,
                transaction,
                operationId,
                restoreNativeModals: false,
                cancellationToken);
            if (nativeFold.HadExternalChange)
                VerifyPresentation(nativeFold.EffectiveState, operationId);
            else
                VerifyPresentationPush(navigationPage, previousStack, page);
            UpdateKnownNavigationPages(navigationPage);
            _lastState = nativeFold.EffectiveState;
            _activeTransaction = null;
            await transaction.CommitAsync();
            MarkSuppressedNativeChangesPending(nativeFold, modalDismissalChangedState: false);
        }
        catch (Exception presentationException)
        {
            _activeTransaction = null;
            try
            {
                await RollbackOrRecoverAsync(transaction, operationId, presentationException);
            }
            finally
            {
                DiscardSuppressedNativeChanges();
            }
            throw;
        }
        finally
        {
            _activeTransaction = null;
            _activeOperationId = previousOperationId;
            _suppressReconciliation = previousSuppressReconciliation;
            if (!previousSuppressReconciliation)
                ScheduleSuppressedNativeChangeDrain();
        }
    }

    private async Task<bool> PopPresentationPageOnMainThreadAsync(
        bool animated,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var navigationPage = ResolveTopNavigationPage(CurrentPage);
        if (navigationPage is null || !_navigationPageStackIds.ContainsKey(navigationPage))
        {
            return false;
        }

        var projection = RequireValidProjection(navigationPage.Navigation.NavigationStack);
        if (projection.Segments.Count == 0 || projection.Segments[^1].PresentationPages.Count == 0)
        {
            return false;
        }

        Page[] previousStack = navigationPage.Navigation.NavigationStack.ToArray();
        Page expectedPage = projection.Segments[^1].PresentationPages[^1];
        var transaction = new MauiPresentationTransaction(this);
        string operationId = CreateOperationId();
        bool previousSuppressReconciliation = _suppressReconciliation;
        string? previousOperationId = _activeOperationId;
        _suppressReconciliation = true;
        _activeOperationId = operationId;
        _activeTransaction = transaction;
        transaction.Retire(expectedPage);
        try
        {
            Page? removed = await _nativeOperations.PopAsync(navigationPage, animated);
            cancellationToken.ThrowIfCancellationRequested();
            SuppressedNativeChangeFold nativeFold = await FoldSuppressedNativeChangesAsync(
                _lastState,
                transaction,
                operationId,
                restoreNativeModals: false,
                cancellationToken);
            if (nativeFold.HadExternalChange)
                VerifyPresentation(nativeFold.EffectiveState, operationId);
            else
                VerifyPresentationPop(navigationPage, previousStack, expectedPage, removed);
            UpdateKnownNavigationPages(navigationPage);
            _lastState = nativeFold.EffectiveState;
            _activeTransaction = null;
            await transaction.CommitAsync();
            MarkSuppressedNativeChangesPending(nativeFold, modalDismissalChangedState: false);
            return true;
        }
        catch (Exception presentationException)
        {
            _activeTransaction = null;
            try
            {
                await RollbackOrRecoverAsync(transaction, operationId, presentationException);
            }
            finally
            {
                DiscardSuppressedNativeChanges();
            }
            throw;
        }
        finally
        {
            _activeTransaction = null;
            _activeOperationId = previousOperationId;
            _suppressReconciliation = previousSuppressReconciliation;
            if (!previousSuppressReconciliation)
                ScheduleSuppressedNativeChangeDrain();
        }
    }

    private static void VerifyPresentationPush(
        NavigationPage navigationPage,
        IReadOnlyList<Page> previousStack,
        Page expectedPage)
    {
        IReadOnlyList<Page> currentStack = navigationPage.Navigation.NavigationStack;
        if (currentStack.Count != previousStack.Count + 1 ||
            !StackPrefixMatches(currentStack, previousStack) ||
            !ReferenceEquals(currentStack[^1], expectedPage))
        {
            throw new InvalidOperationException("Native presentation push did not produce the expected stack.");
        }

        MauiNavigationStackProjection projection = RequireValidProjection(currentStack);
        if (projection.Segments.Count == 0 ||
            projection.Segments[^1].PresentationPages.Count == 0 ||
            !ReferenceEquals(projection.Segments[^1].PresentationPages[^1], expectedPage))
        {
            throw new InvalidOperationException("Native presentation push did not produce the expected projection.");
        }
    }

    private static void VerifyPresentationPop(
        NavigationPage navigationPage,
        IReadOnlyList<Page> previousStack,
        Page expectedPage,
        Page? removedPage)
    {
        IReadOnlyList<Page> currentStack = navigationPage.Navigation.NavigationStack;
        if (!ReferenceEquals(removedPage, expectedPage) ||
            currentStack.Count != previousStack.Count - 1 ||
            !StackPrefixMatches(previousStack, currentStack))
        {
            throw new InvalidOperationException("Native presentation pop did not produce the expected stack.");
        }

        RequireValidProjection(currentStack);
    }

    private static bool StackPrefixMatches(IReadOnlyList<Page> longer, IReadOnlyList<Page> prefix)
    {
        if (longer.Count < prefix.Count)
            return false;

        for (var index = 0; index < prefix.Count; index++)
            if (!ReferenceEquals(longer[index], prefix[index]))
                return false;

        return true;
    }

    private static MauiNavigationStackProjection RequireValidProjection(IReadOnlyList<Page> pages)
    {
        var projection = MauiNavigationStackProjection.Create(pages);
        if (projection.Error is not { } error)
        {
            return projection;
        }

        throw new InvalidOperationException(
            $"Native navigation stack is invalid at page index {error.PageIndex}: {error.Message}");
    }

    private NavigationPage? ResolveTopNavigationPage(Page? page)
    {
        if (page is null)
        {
            return null;
        }

        var topModal = page.Navigation.ModalStack.LastOrDefault();
        if (topModal is not null && !ReferenceEquals(topModal, page))
        {
            return ResolveTopNavigationPage(topModal);
        }

        if (_branchHostPages.TryGetValue(page, out IMauiBranchHost? host))
            return host.SelectedBranchPage is { } selectedPage
                ? ResolveTopNavigationPage(selectedPage)
                : null;

        return page as NavigationPage;
    }

    private async Task<Page> MaterializeNodeAsync(
        NavigationNode node,
        Page? existingPage,
        string operationId,
        bool isNavigationTarget,
        CancellationToken cancellationToken,
        bool wasResurfacedTarget = false,
        MauiBranchHostPlacement placement = MauiBranchHostPlacement.Nested)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return node switch
        {
            StackNode stack => await MaterializeStackAsync(
                stack,
                existingPage as NavigationPage,
                operationId,
                isNavigationTarget,
                cancellationToken,
                wasResurfacedTarget),
            BranchHostNode branchHost => await MaterializeBranchHostAsync(
                branchHost,
                existingPage,
                operationId,
                isNavigationTarget,
                cancellationToken,
                wasResurfacedTarget,
                placement),
            ModalNode modal when modal.Content is null &&
                                existingPage is not null &&
                                StringComparer.Ordinal.Equals(GetRouteEntryId(existingPage), modal.RouteEntry.Id)
                => await UpdateReusedRouteModalPageAsync(
                    modal,
                    existingPage,
                    isNavigationTarget,
                    wasResurfacedTarget,
                    cancellationToken),
            ModalNode modal when modal.Content is null
                => await CreateRoutePageAsync(modal.RouteEntry, cancellationToken),
            ModalNode modal => await MaterializeNodeAsync(
                modal.Content!,
                existingPage,
                operationId,
                isNavigationTarget,
                cancellationToken,
                wasResurfacedTarget,
                MauiBranchHostPlacement.ModalContent),
            _ => throw new NotSupportedException($"Navigation node '{node.GetType().Name}' is not supported by the MAUI presenter.")
        };
    }

    private async Task<Page> UpdateReusedRouteModalPageAsync(
        ModalNode modal,
        Page existingPage,
        bool isNavigationTarget,
        bool wasResurfacedTarget,
        CancellationToken cancellationToken)
    {
        await UpdateRoutePageAsync(
            existingPage,
            modal.RouteEntry,
            new MauiRoutePageUpdateContext(
                ClassifyReuseKind(isNavigationTarget, wasResurfacedTarget)),
            cancellationToken);
        return existingPage;
    }

    private async Task<Page> MaterializeStackAsync(
        StackNode stack,
        NavigationPage? existingPage,
        string operationId,
        bool isNavigationTarget,
        CancellationToken cancellationToken,
        bool wasResurfacedTarget = false)
    {
        if (stack.Entries.Count == 0)
        {
            return CreateEmptyPage();
        }

        if (existingPage is not null &&
            !_branchHostPages.ContainsKey(existingPage) &&
            StringComparer.Ordinal.Equals(GetHostId(existingPage), stack.Id) &&
            StackRootMatches(existingPage, stack))
        {
            TrackNavigationPage(existingPage, stack.Id);
            await ReconcileNavigationStackAsync(
                existingPage,
                stack,
                isNavigationTarget,
                cancellationToken,
                wasResurfacedTarget);
            UpdateKnownNavigationPages(existingPage);
            return existingPage;
        }

        var root = await CreateRoutePageAsync(stack.Entries[0], cancellationToken);
        var navigationPage = new NavigationPage(root);
        RegisterPage(navigationPage);
        _activeTransaction?.TrackCreated(navigationPage);
        SetHostId(navigationPage, stack.Id);
        SetRouteEntryId(root, stack.Entries[0].Id);
        WritePageLifecycle(NavigationDiagnosticEventKind.PresentationPageCreated, navigationPage, "NavigationPage was created.");
        TrackNavigationPage(navigationPage, stack.Id);

        for (var i = 1; i < stack.Entries.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = await CreateRoutePageAsync(stack.Entries[i], cancellationToken);
            await _nativeOperations.PushAsync(navigationPage, page, animated: false);
            cancellationToken.ThrowIfCancellationRequested();
        }

        UpdateKnownNavigationPages(navigationPage);
        return navigationPage;
    }

    private async Task ReconcileNavigationStackAsync(
        NavigationPage navigationPage,
        StackNode stack,
        bool isNavigationTarget,
        CancellationToken cancellationToken,
        bool wasResurfacedTarget = false)
    {
        var currentStack = navigationPage.Navigation.NavigationStack;
        var currentProjection = RequireValidProjection(currentStack);
        var previousStackCount = currentProjection.Segments.Count;
        var commonCount = CommonRoutePrefix(currentProjection.Segments, stack.Entries);
        var retainedNativePageCount = currentProjection.NativePageCountForSegmentPrefix(commonCount);
        var replacementPages = new List<Page>(Math.Max(0, stack.Entries.Count - commonCount));
        for (var i = commonCount; i < stack.Entries.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            replacementPages.Add(await CreateRoutePageAsync(stack.Entries[i], cancellationToken));
        }

        var nativePopCount = Math.Max(0, navigationPage.Navigation.NavigationStack.Count - retainedNativePageCount);
        bool animatePop = _activePresentationOperation?.ResolveAnimated(
            MauiPresentationOperationKind.StackPop,
            stack.Id,
            isNavigationTarget && nativePopCount == 1 && replacementPages.Count == 0) == true;
        while (navigationPage.Navigation.NavigationStack.Count > retainedNativePageCount)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _activeTransaction?.Retire(navigationPage.Navigation.NavigationStack[^1]);
            var removed = await _nativeOperations.PopAsync(navigationPage, animatePop);
            cancellationToken.ThrowIfCancellationRequested();
            animatePop = false;
            if (removed is not null)
            {
                await DetachPageTreeAsync(removed);
            }
        }

        bool animatePush = _activePresentationOperation?.ResolveAnimated(
            MauiPresentationOperationKind.StackPush,
            stack.Id,
            isNavigationTarget && nativePopCount == 0 && replacementPages.Count == 1) == true;
        foreach (Page page in replacementPages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _nativeOperations.PushAsync(navigationPage, page, animatePush);
            cancellationToken.ThrowIfCancellationRequested();
            animatePush = false;
        }

        var updatedProjection = RequireValidProjection(navigationPage.Navigation.NavigationStack);
        await UpdateReusedStackPagesAsync(
            navigationPage,
            updatedProjection.Segments,
            stack.Entries,
            commonCount,
            isNavigationTarget,
            previousStackCount,
            wasResurfacedTarget,
            cancellationToken);
        UpdateKnownNavigationPages(navigationPage);
    }

    private static bool StackRootMatches(NavigationPage navigationPage, StackNode stack)
    {
        var projection = MauiNavigationStackProjection.Create(navigationPage.Navigation.NavigationStack);
        return projection.IsValid &&
               projection.Segments.Count > 0 &&
               stack.Entries.Count > 0 &&
               StringComparer.Ordinal.Equals(projection.Segments[0].RouteEntryId, stack.Entries[0].Id);
    }

    private static int CommonRoutePrefix(
        IReadOnlyList<MauiNavigationStackSegment> segments,
        IReadOnlyList<RouteEntry> entries)
    {
        var count = Math.Min(segments.Count, entries.Count);
        var common = 0;
        for (var i = 0; i < count; i++)
        {
            if (!StringComparer.Ordinal.Equals(segments[i].RouteEntryId, entries[i].Id))
            {
                break;
            }

            common++;
        }

        return common;
    }

    private async Task<Page> MaterializeBranchHostAsync(
        BranchHostNode branchHost,
        Page? existingPage,
        string operationId,
        bool isNavigationTarget,
        CancellationToken cancellationToken,
        bool wasResurfacedTarget,
        MauiBranchHostPlacement placement)
    {
        MauiBranchHostFactorySelection selection = ResolveBranchHostFactory(branchHost.Id);
        IMauiBranchHost? host = null;
        if (existingPage is not null &&
            _branchHostPages.TryGetValue(existingPage, out IMauiBranchHost? existingHost) &&
            _branchHostFactories.TryGetValue(existingPage, out IMauiBranchHostFactory? existingFactory) &&
            StringComparer.Ordinal.Equals(GetHostId(existingPage), branchHost.Id) &&
            ReferenceEquals(existingFactory, selection.Factory))
        {
            host = existingHost;
        }

        if (host is null)
        {
            if (existingPage is not null && _branchHostPages.ContainsKey(existingPage))
                _activeTransaction?.Retire(existingPage);

            host = await selection.Factory.CreateAsync(
                new MauiBranchHostCreationContext(
                    branchHost,
                    placement,
                    _activeNavigationPresentationContext ?? throw new InvalidOperationException(
                        "A branch-host was materialized without presentation context."),
                    _services),
                cancellationToken);
            ArgumentNullException.ThrowIfNull(host);
            if (!_nativeTreeEpoch.IsOpen)
            {
                await host.DisposeAsync();
                throw new MauiNativeTreeInvalidatedException();
            }
            if (host.Page is null)
                throw new InvalidOperationException("A MAUI branch-host factory returned a null page.");

            if (host is IMauiBranchHostNativeOperations nativeAware)
                nativeAware.SetNativeOperations(_nativeOperations);

            RegisterPage(host.Page);
            _branchHostPages[host.Page] = host;
            _branchHostFactories[host.Page] = selection.Factory;
            if (!ReferenceEquals(host.Page, existingPage))
            {
                _activeTransaction?.TrackCreated(host.Page);
                WritePageLifecycle(
                    NavigationDiagnosticEventKind.PresentationPageCreated,
                    host.Page,
                    "Branch-host page was created.");
            }
        }

        SetHostId(host.Page, branchHost.Id);
        TrackBranchHost(host);
        MauiBranchHostBranch[] hostBranches = host.Branches.ToArray();
        var stagedBranches = new List<MauiBranchHostBranch>(branchHost.Branches.Count);
        const MauiBranchHostPlacement childPlacement = MauiBranchHostPlacement.Nested;
        foreach (NavigationBranch branch in branchHost.Branches)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Page? existingBranchPage = hostBranches.FirstOrDefault(candidate =>
                StringComparer.Ordinal.Equals(candidate.Id, branch.Id))?.Page;
            Page page = await MaterializeNodeAsync(
                branch.Content,
                existingBranchPage,
                operationId,
                isNavigationTarget && StringComparer.Ordinal.Equals(branch.Id, branchHost.SelectedBranchId),
                cancellationToken,
                wasResurfacedTarget,
                childPlacement);
            ApplyBranchChrome(page, branch);
            SetBranchId(page, branch.Id);
            stagedBranches.Add(new MauiBranchHostBranch(branch.Id, branch.Title, page));
        }

        if (_activeTransaction is { } activeTransaction)
        {
            foreach (MauiBranchHostBranch previousBranch in hostBranches)
            {
                if (!stagedBranches.Any(current => ReferenceEquals(current.Page, previousBranch.Page)))
                    activeTransaction.Retire(previousBranch.Page);
            }
        }

        IMauiBranchHostUpdate update = await host.ApplyAsync(
            new MauiBranchHostUpdateContext(
                branchHost,
                placement,
                stagedBranches,
                branchHost.SelectedBranchId,
                _activeNavigationPresentationContext ?? throw new InvalidOperationException(
                    "A branch-host was updated without presentation context.")),
            cancellationToken);
        ArgumentNullException.ThrowIfNull(update);
        if (!_nativeTreeEpoch.IsOpen)
        {
            await update.DisposeAsync();
            throw new MauiNativeTreeInvalidatedException();
        }
        if (_activeTransaction is { } transaction)
        {
            transaction.TrackBranchHostUpdate(update);
            VerifyAppliedBranchPages(host, stagedBranches);
        }
        else
        {
            try
            {
                VerifyAppliedBranchPages(host, stagedBranches);
                await update.CommitAsync(cancellationToken);
            }
            catch
            {
                await update.RollbackAsync(CancellationToken.None);
                throw;
            }
            finally
            {
                await update.DisposeAsync();
            }
        }
        return host.Page;
    }

    private static void VerifyAppliedBranchPages(
        IMauiBranchHost host,
        IReadOnlyList<MauiBranchHostBranch> stagedBranches)
    {
        IReadOnlyList<MauiBranchHostBranch> presentedBranches = host.Branches;
        if (presentedBranches.Count != stagedBranches.Count)
        {
            throw new InvalidOperationException(
                $"Branch host '{GetHostId(host.Page) ?? host.Page.GetType().Name}' did not retain the supplied branch pages: " +
                $"expected {stagedBranches.Count} branches but observed {presentedBranches.Count}.");
        }

        for (var index = 0; index < stagedBranches.Count; index++)
        {
            MauiBranchHostBranch staged = stagedBranches[index];
            MauiBranchHostBranch presented = presentedBranches[index];
            if (!StringComparer.Ordinal.Equals(presented.Id, staged.Id) ||
                !ReferenceEquals(presented.Page, staged.Page))
            {
                throw new InvalidOperationException(
                    $"Branch host '{GetHostId(host.Page) ?? host.Page.GetType().Name}' did not retain the supplied page " +
                    $"for branch '{staged.Id}' at index {index}.");
            }
        }
    }

    private MauiBranchHostFactorySelection ResolveBranchHostFactory(string branchHostId)
    {
        if (_presentationOptions.TryGetBranchHost(branchHostId, out MauiBranchHostRegistration? registration))
            return new MauiBranchHostFactorySelection(registration.Factory);

        return new MauiBranchHostFactorySelection(_defaultBranchHostFactory);
    }

    private sealed record MauiBranchHostFactorySelection(IMauiBranchHostFactory Factory);

    private static void ApplyBranchChrome(Page page, NavigationBranch branch)
    {
        page.Title = branch.Title;

        if (page is NavigationPage navigationPage &&
            navigationPage.Navigation.NavigationStack.Count > 0)
        {
            navigationPage.IconImageSource = navigationPage.Navigation.NavigationStack[0].IconImageSource;
        }
    }

    private async Task ApplyModalsAsync(
        Page root,
        IReadOnlyList<ModalNode> modals,
        string operationId,
        CancellationToken cancellationToken)
    {
        var modalStack = root.Navigation.ModalStack;
        var previousModalCount = modalStack.Count;
        var commonCount = CommonModalPrefix(modalStack, modals);
        var modalPushCount = modals.Count - commonCount;
        var replacementModals = new List<Page>(Math.Max(0, modals.Count - commonCount));
        for (var i = commonCount; i < modals.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Page modalPage = modals[i].Content is null
                ? await CreateRoutePageAsync(modals[i].RouteEntry, cancellationToken)
                : await MaterializeNodeAsync(
                    modals[i].Content!,
                    null,
                    operationId,
                    isNavigationTarget: i == modals.Count - 1,
                    cancellationToken,
                    placement: MauiBranchHostPlacement.ModalContent);
            MauiPresentationMetadata.SetModalId(modalPage, modals[i].Id);
            MauiPresentationMetadata.SetModalRouteEntryId(modalPage, modals[i].RouteEntry.Id);
            TrackModalPage(modalPage);
            replacementModals.Add(modalPage);
        }

        IReadOnlyList<Page> liveModalStack = root.Navigation.ModalStack;
        var modalPopCount = Math.Max(0, liveModalStack.Count - commonCount);
        string? poppedModalId = modalPopCount == 1
            ? GetModalId(liveModalStack[^1])
            : null;
        bool animatePop = poppedModalId is not null &&
            _activePresentationOperation?.ResolveAnimated(
                MauiPresentationOperationKind.ModalPop,
                poppedModalId,
                modalPopCount == 1 && modalPushCount == 0) == true;
        while (root.Navigation.ModalStack.Count > commonCount)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _activeTransaction?.Retire(root.Navigation.ModalStack[^1]);
            var removed = await _nativeOperations.PopModalAsync(root, animatePop);
            animatePop = false;
            if (removed is not null)
            {
                await DetachPageTreeAsync(removed);
            }
        }

        bool animatePush = replacementModals.Count == 1 &&
            _activePresentationOperation?.ResolveAnimated(
                MauiPresentationOperationKind.ModalPush,
                GetModalId(replacementModals[0])!,
                modalPopCount == 0 && modalPushCount == 1) == true;
        foreach (Page modalPage in replacementModals)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _nativeOperations.PushModalAsync(root, modalPage, animatePush);
            animatePush = false;
        }

        await UpdateReusedModalPagesAsync(
            root,
            modals,
            commonCount,
            previousModalCount,
            operationId,
            cancellationToken);
    }

    private int CommonModalPrefix(IReadOnlyList<Page> pages, IReadOnlyList<ModalNode> modals)
    {
        var count = Math.Min(pages.Count, modals.Count);
        var common = 0;
        for (var i = 0; i < count; i++)
        {
            if (!ModalPageMatches(pages[i], modals[i]))
            {
                break;
            }

            common++;
        }

        return common;
    }

    private bool ModalPageMatches(Page page, ModalNode modal)
    {
        if (!StringComparer.Ordinal.Equals(GetModalId(page), modal.Id))
        {
            return false;
        }

        return modal.Content is null
            ? StringComparer.Ordinal.Equals(GetRouteEntryId(page), modal.RouteEntry.Id)
            : CanReuseNodePage(modal.Content, page);
    }

    private bool CanReuseNodePage(NavigationNode node, Page? existingPage)
    {
        return node switch
        {
            StackNode stack => existingPage is NavigationPage navigationPage &&
                               !_branchHostPages.ContainsKey(existingPage) &&
                               StringComparer.Ordinal.Equals(GetHostId(navigationPage), stack.Id) &&
                               StackRootMatches(navigationPage, stack),
            BranchHostNode branchHost => existingPage is not null &&
                                         _branchHostPages.TryGetValue(existingPage, out IMauiBranchHost? host) &&
                                         ReferenceEquals(host.Page, existingPage) &&
                                         StringComparer.Ordinal.Equals(GetHostId(existingPage), branchHost.Id),
            ModalNode modal => modal.Content is null
                ? existingPage is not null &&
                  StringComparer.Ordinal.Equals(GetRouteEntryId(existingPage), modal.RouteEntry.Id)
                : CanReuseNodePage(modal.Content, existingPage),
            _ => false
        };
    }

    private async ValueTask<Page> CreateRoutePageAsync(
        RouteEntry entry,
        CancellationToken cancellationToken)
    {
        var page = await _pageFactory.CreatePageAsync(entry, cancellationToken);
        RegisterPage(page);
        _activeTransaction?.TrackCreated(page);
        SetRouteEntryId(page, entry.Id);
        WritePageLifecycle(NavigationDiagnosticEventKind.PresentationPageCreated, page, "Route page was created.");
        return page;
    }

    private async ValueTask UpdateReusedStackPagesAsync(
        NavigationPage navigationPage,
        IReadOnlyList<MauiNavigationStackSegment> segments,
        IReadOnlyList<RouteEntry> entries,
        int commonCount,
        bool isNavigationTarget,
        int previousStackCount,
        bool wasResurfacedTarget,
        CancellationToken cancellationToken)
    {
        var count = Math.Min(commonCount, Math.Min(segments.Count, entries.Count));
        for (var i = 0; i < count; i++)
        {
            // Native Back can shorten the retained prefix during creation or a previous update.
            MauiNavigationStackSegment segment = segments[i];
            IReadOnlyList<Page> pages = navigationPage.Navigation.NavigationStack;
            if (segment.StartIndex >= pages.Count ||
                !ReferenceEquals(pages[segment.StartIndex], segment.RoutePage) ||
                !StringComparer.Ordinal.Equals(GetRouteEntryId(segment.RoutePage), entries[i].Id))
            {
                break;
            }

            await UpdateRoutePageAsync(
                segment.RoutePage,
                entries[i],
                new MauiRoutePageUpdateContext(
                    ClassifyReuseKind(
                        isNavigationTarget && i == entries.Count - 1,
                        wasResurfacedTarget || previousStackCount > entries.Count)),
                cancellationToken);
        }
    }

    private async Task UpdateReusedModalPagesAsync(
        Page root,
        IReadOnlyList<ModalNode> modals,
        int commonCount,
        int previousModalCount,
        string operationId,
        CancellationToken cancellationToken)
    {
        for (var i = 0; i < commonCount; i++)
        {
            // Native dismissals can shrink the stack while creating or updating pages.
            IReadOnlyList<Page> pages = root.Navigation.ModalStack;
            if (i >= pages.Count)
                break;

            Page modalPage = pages[i];
            if (!ModalPageMatches(modalPage, modals[i]))
                break;

            if (modals[i].Content is null)
            {
                await UpdateRoutePageAsync(
                    modalPage,
                    modals[i].RouteEntry,
                    new MauiRoutePageUpdateContext(
                        ClassifyReuseKind(
                            i == modals.Count - 1,
                            previousModalCount > modals.Count)),
                    cancellationToken);
                continue;
            }

            await MaterializeNodeAsync(
                modals[i].Content!,
                modalPage,
                operationId,
                isNavigationTarget: i == modals.Count - 1,
                cancellationToken,
                wasResurfacedTarget: previousModalCount > modals.Count,
                placement: MauiBranchHostPlacement.ModalContent);

            // If this host disappeared during the update, the dismissal still belongs to its previous shell.
            if (IsModalPresented(modalPage))
                MauiPresentationMetadata.SetModalRouteEntryId(modalPage, modals[i].RouteEntry.Id);
        }
    }

    private static MauiRoutePageReuseKind ClassifyReuseKind(bool isNavigationTarget, bool wasResurfaced)
    {
        if (!isNavigationTarget)
        {
            return MauiRoutePageReuseKind.NonTargetReuse;
        }

        return wasResurfaced
            ? MauiRoutePageReuseKind.ResurfacedTarget
            : MauiRoutePageReuseKind.ExplicitTarget;
    }

    private async ValueTask UpdateRoutePageAsync(
        Page page,
        RouteEntry entry,
        MauiRoutePageUpdateContext context,
        CancellationToken cancellationToken)
    {
        _activeTransaction?.RecordUpdate(page);
        SetRouteEntryId(page, entry.Id);
        await _pageFactory.UpdatePageAsync(page, entry, context, cancellationToken);
    }

    private Page CreateOrReuseEmptyRootHost(Page? existingPage)
    {
        return existingPage is not null && !MauiNavigationContainer.IsContainer(existingPage, _branchHostPages)
            ? existingPage
            : CreateEmptyPage();
    }

    private Page CreateEmptyPage()
    {
        var page = new ContentPage
        {
            Title = "Empty",
            Content = new Grid()
        };
        RegisterPage(page);
        _activeTransaction?.TrackCreated(page);
        WritePageLifecycle(NavigationDiagnosticEventKind.PresentationPageCreated, page, "Empty page was created.");
        return page;
    }

    private async ValueTask SetCurrentPageAsync(Page? page)
    {
        if (ReferenceEquals(CurrentPage, page))
        {
            SetAttachedWindowPage(page);

            return;
        }

        var previous = CurrentPage;
        Page[] presentedModals = previous is null
            ? []
            : _trackedModalPages.Where(IsModalPresented).ToArray();
        CurrentPage = page;

        SetAttachedWindowPage(page);
        // A modal the root change itself took off screen was removed by the presenter, not dismissed by the user.
        foreach (Page modalPage in presentedModals)
        {
            if (IsModalPresented(modalPage))
                continue;

            _pendingModalDismissals.Remove(modalPage);
            _activeTransaction?.Retire(modalPage);
        }

        _activeTransaction?.RecordRootChange();
        if (_activeTransaction is null)
            InvokeRootPageChanged(page);

        if (previous is not null && !ReferenceEquals(previous, page))
        {
            if (_activeTransaction is not null)
                _activeTransaction.Retire(previous);
            else
                await DetachPageTreeAsync(previous);
        }
    }

    private void SetAttachedWindowPage(Page? page)
    {
        if (_attachedWindow is null || ReferenceEquals(_attachedWindow.Page, page))
        {
            return;
        }

        _nativeOperations.SetWindowPage(_attachedWindow, page);
    }

    private void InvokeRootPageChanged(Page? page)
    {
        EventHandler<Page?>? handlers = RootPageChanged;
        if (handlers is null)
            return;

        foreach (Delegate handler in handlers.GetInvocationList())
        {
            if (page is not null && !ReferenceEquals(CurrentPage, page))
                break;
            if (handler is not EventHandler<Page?> typedHandler)
                continue;

            try
            {
                typedHandler(this, page);
            }
            catch (Exception ex)
            {
                _diagnostics.WriteFailure(
                    NavigationDiagnosticEventKind.DiagnosticObserverFailed,
                    LifecycleOperationId(),
                    "A root-page observer failed.",
                    ex,
                    includeExceptionMessage: true,
                    phase: NavigationDiagnosticPhase.Diagnostics);
            }
        }
    }

    private Page? ResolveTopPresentedPage(Page? page)
    {
        var current = page;

        while (current is not null)
        {
            var topModal = current.Navigation.ModalStack.LastOrDefault();
            if (topModal is not null && !ReferenceEquals(topModal, current))
            {
                current = topModal;
                continue;
            }

            Page? next = _branchHostPages.TryGetValue(current, out IMauiBranchHost? host)
                ? host.SelectedBranchPage
                : current is NavigationPage navigationPage
                    ? navigationPage.CurrentPage
                    : null;

            if (next is null || ReferenceEquals(next, current))
            {
                return current;
            }

            current = next;
        }

        return null;
    }

    private void UpdateKnownNavigationPages(NavigationPage navigationPage)
    {
        _navigationPageKnownPages[navigationPage] = navigationPage.Navigation.NavigationStack
            .ToArray();
    }

    private void TrackNavigationPage(NavigationPage navigationPage, string stackId)
    {
        var wasTracked = _navigationPageStackIds.ContainsKey(navigationPage);
        _navigationPageStackIds[navigationPage] = stackId;
        navigationPage.Popped -= OnNavigationPagePopped;
        navigationPage.Popped += OnNavigationPagePopped;
        navigationPage.PoppedToRoot -= OnNavigationPagePoppedToRoot;
        navigationPage.PoppedToRoot += OnNavigationPagePoppedToRoot;
        UpdateKnownNavigationPages(navigationPage);

        if (!wasTracked)
        {
            WriteHandlerLifecycle(
                NavigationDiagnosticEventKind.PresentationHandlerAttached,
                navigationPage,
                "NavigationPage.Popped/PoppedToRoot",
                "Navigation stack handlers were attached.");
        }
    }

    private void UntrackNavigationPage(NavigationPage navigationPage)
    {
        var wasTracked = _navigationPageStackIds.Remove(navigationPage);
        _navigationPageKnownPages.Remove(navigationPage);
        navigationPage.Popped -= OnNavigationPagePopped;
        navigationPage.PoppedToRoot -= OnNavigationPagePoppedToRoot;

        if (wasTracked)
        {
            WriteHandlerLifecycle(
                NavigationDiagnosticEventKind.PresentationHandlerDetached,
                navigationPage,
                "NavigationPage.Popped/PoppedToRoot",
                "Navigation stack handlers were detached.");
        }
    }

    private void TrackBranchHost(IMauiBranchHost host)
    {
        if (!_branchHostPages.ContainsKey(host.Page))
            _branchHostPages[host.Page] = host;

        host.SelectionChanged -= OnBranchHostSelectionChanged;
        host.SelectionChanged += OnBranchHostSelectionChanged;
        if (_trackedBranchHosts.Add(host))
        {
            WriteHandlerLifecycle(
                NavigationDiagnosticEventKind.PresentationHandlerAttached,
                host.Page,
                "IMauiBranchHost.SelectionChanged",
                "Branch-host selection handler was attached.");
        }
    }

    private void UntrackBranchHost(IMauiBranchHost host)
    {
        host.SelectionChanged -= OnBranchHostSelectionChanged;
        if (_trackedBranchHosts.Remove(host))
        {
            WriteHandlerLifecycle(
                NavigationDiagnosticEventKind.PresentationHandlerDetached,
                host.Page,
                "IMauiBranchHost.SelectionChanged",
                "Branch-host selection handler was detached.");
        }
    }

    private void OnBranchHostSelectionChanged(
        object? sender,
        MauiBranchHostSelectionChangedEventArgs e)
    {
        if (sender is not IMauiBranchHost host ||
            !StringComparer.Ordinal.Equals(host.SelectedBranchId, e.BranchId))
            return;

        if (!_pageEpochs.TryGetValue(host.Page, out MauiNativeTreeEpoch? epoch))
            return;

        epoch.PendingBranchHostSelections[host] = e.BranchId;
        if (!_suppressReconciliation)
            ScheduleSuppressedNativeChangeDrain();
    }

    private Task ReconcileBranchHostSelectionAsync(IMauiBranchHost host, string branchId)
    {
        if (_suppressReconciliation ||
            !_branchHostPages.TryGetValue(host.Page, out IMauiBranchHost? trackedHost) ||
            !ReferenceEquals(trackedHost, host) ||
            host.Branches.FirstOrDefault(branch =>
                StringComparer.Ordinal.Equals(branch.Id, branchId)) is not { } branch)
        {
            return Task.CompletedTask;
        }

        string? branchHostId = GetHostId(host.Page);
        if (string.IsNullOrWhiteSpace(branchHostId))
            return Task.CompletedTask;

        var updatedWindow = UpdateWindowForPresentedNode(
            host.Page,
            node => UpdateBranchHostSelection(node, branchHostId, branchId));
        if (updatedWindow is not null)
        {
            RequestReconciliation(
                _lastState.ReplaceWindow(updatedWindow),
                NavigationReconciliationSource.BranchChanged,
                "Native branch-host selection changed.");
        }

        return Task.CompletedTask;
    }

    private void TrackModalPage(Page modalPage)
    {
        modalPage.Disappearing -= OnModalPageDisappearing;
        modalPage.Disappearing += OnModalPageDisappearing;

        if (_trackedModalPages.Add(modalPage))
        {
            WriteHandlerLifecycle(
                NavigationDiagnosticEventKind.PresentationHandlerAttached,
                modalPage,
                "Page.Disappearing",
                "Modal dismissal handler was attached.");
        }
    }

    private void UntrackModalPage(Page modalPage)
    {
        modalPage.Disappearing -= OnModalPageDisappearing;
        _pendingModalDismissals.Remove(modalPage);

        if (_trackedModalPages.Remove(modalPage))
        {
            WriteHandlerLifecycle(
                NavigationDiagnosticEventKind.PresentationHandlerDetached,
                modalPage,
                "Page.Disappearing",
                "Modal dismissal handler was detached.");
        }
    }

    private ValueTask DetachPageTreeAsync(Page page)
    {
        if (_activeTransaction is not null)
        {
            _activeTransaction.Retire(page);
            return ValueTask.CompletedTask;
        }

        return DetachPageTreeWithFailuresAsync(page);
    }

    private async ValueTask DetachPageTreeWithFailuresAsync(Page page)
    {
        var failures = new List<Exception>();
        await DetachPageTreeAsync(
            page,
            new HashSet<Page>(ReferenceEqualityComparer.Instance),
            failures);
        if (failures.Count > 0)
            throw new AggregateException("One or more pages could not be fully released.", failures);
    }

    private async ValueTask DetachPageTreeAsync(
        Page page,
        HashSet<Page> visited,
        List<Exception> failures)
    {
        if (!_nativeTreeEpoch.IsOpen || !visited.Add(page))
        {
            return;
        }

        var shouldRelease = MarkPageReleased(page);
        var pageReleaseSucceeded = shouldRelease;
        if (shouldRelease)
        {
            try
            {
                page.BindingContext = null;
            }
            catch (Exception ex)
            {
                failures.Add(ex);
                pageReleaseSucceeded = false;
            }
        }

        UntrackModalPage(page);

        foreach (var modalPage in page.Navigation.ModalStack.ToArray())
        {
            if (!ReferenceEquals(modalPage, page))
            {
                await DetachPageTreeAsync(modalPage, visited, failures);
            }
        }

        if (_branchHostPages.Remove(page, out IMauiBranchHost? branchHost) && branchHost is not null)
        {
            _branchHostFactories.Remove(page);
            _pendingBranchHostSelections.Remove(branchHost);
            UntrackBranchHost(branchHost);
            Page[] branchPages = branchHost.Branches
                .Select(static branch => branch.Page)
                .ToArray();
            foreach (Page branchPage in branchPages)
                await DetachPageTreeAsync(branchPage, visited, failures);

            try
            {
                await branchHost.DisposeAsync();
            }
            catch (Exception ex)
            {
                failures.Add(ex);
                pageReleaseSucceeded = false;
            }

            if (pageReleaseSucceeded)
                ForgetPage(page);
            return;
        }

        switch (page)
        {
            case NavigationPage navigationPage:
                UntrackNavigationPage(navigationPage);
                foreach (var child in navigationPage.Navigation.NavigationStack.Reverse().ToArray())
                {
                    await DetachPageTreeAsync(child, visited, failures);
                }

                // A route may map to a NavigationPage itself; it holds its entry's lease like any route page.
                // Stack containers carry no route entry and are not the factory's.
                if (shouldRelease && GetRouteEntryId(navigationPage) is not null)
                {
                    try
                    {
                        await _pageFactory.ReleasePageAsync(navigationPage);
                    }
                    catch (Exception ex)
                    {
                        failures.Add(ex);
                        pageReleaseSucceeded = false;
                    }
                }

                break;
            default:
                if (shouldRelease)
                {
                    try
                    {
                        if (IsPresentationPage(page))
                            await _pageFactory.ReleasePresentationPageAsync(page);
                        else
                            await _pageFactory.ReleasePageAsync(page);
                    }
                    catch (Exception ex)
                    {
                        failures.Add(ex);
                        pageReleaseSucceeded = false;
                    }
                }

                break;
        }

        if (pageReleaseSucceeded)
            ForgetPage(page);
    }

    private bool MarkPageReleased(Page page)
    {
        lock (_releaseGate)
        {
            if (_releasedPages.TryGetValue(page, out _))
                return false;

            _releasedPages.Add(page, new ReleasedPageMarker());
        }

        WritePageLifecycle(NavigationDiagnosticEventKind.PresentationPageReleased, page, "Page was released.");
        return true;
    }

    private void OnNavigationPagePopped(object? sender, NavigationEventArgs e)
    {
        if (sender is not NavigationPage navigationPage)
        {
            return;
        }

        if (!_navigationPageStackIds.TryGetValue(navigationPage, out var stackId))
        {
            return;
        }

        if (_suppressReconciliation)
        {
            CaptureSuppressedNavigationPop(navigationPage, stackId, e.Page);
            return;
        }

        MauiNativeTreeEpoch epoch = EpochFor(navigationPage);
        // Retirement can remove the tracking snapshot before queued cleanup gets the lock.
        Page[] removedPages = [];
        if (_navigationPageKnownPages.TryGetValue(navigationPage, out var knownPages))
        {
            var remainingPages = navigationPage.Navigation.NavigationStack
                .ToHashSet(ReferenceEqualityComparer.Instance);
            removedPages = knownPages.Where(page => !remainingPages.Contains(page)).Reverse().ToArray();
        }

        QueueNativeCleanupForEpoch(epoch, async () =>
        {
            HashSet<Page> livePages = CollectLivePages(CurrentPage);
            foreach (Page removedPage in removedPages)
            {
                if (!epoch.IsOpen)
                    return;
                if (!livePages.Contains(removedPage))
                    await DetachPageTreeAsync(removedPage);
            }

            if (!livePages.Contains(navigationPage) ||
                !CanMutatePage(navigationPage) ||
                !_navigationPageStackIds.TryGetValue(navigationPage, out var currentStackId) ||
                !StringComparer.Ordinal.Equals(currentStackId, stackId))
            {
                return;
            }

            UpdateKnownNavigationPages(navigationPage);
            ReconcileStackFromNative(stackId, navigationPage);
        });
    }

    private void OnNavigationPagePoppedToRoot(object? sender, NavigationEventArgs e)
    {
        OnNavigationPagePopped(sender, e);
    }

    private void CaptureSuppressedNavigationPop(
        NavigationPage navigationPage,
        string stackId,
        Page poppedPage)
    {
        Page[] remainingPages = navigationPage.Navigation.NavigationStack.ToArray();
        if (_suppressedNavigationPops.TryGetValue(navigationPage, out SuppressedNavigationPop? existing) &&
            StringComparer.Ordinal.Equals(existing.StackId, stackId))
        {
            Page[] updatedKnownPages = existing.KnownPages.Any(page => ReferenceEquals(page, poppedPage))
                ? existing.KnownPages.ToArray()
                : [.. existing.KnownPages, poppedPage];
            _suppressedNavigationPops[navigationPage] = existing with
            {
                KnownPages = updatedKnownPages,
                RemainingPages = remainingPages
            };
            return;
        }

        Page[] knownPages;
        if (_navigationPageKnownPages.TryGetValue(navigationPage, out IReadOnlyList<Page>? known))
        {
            knownPages = known.ToArray();
        }
        else
        {
            knownPages = [.. remainingPages, poppedPage];
        }

        if (!knownPages.Any(page => ReferenceEquals(page, poppedPage)))
            knownPages = [.. knownPages, poppedPage];

        _suppressedNavigationPops[navigationPage] = new SuppressedNavigationPop(
            navigationPage,
            _attachedWindowId ?? _lastState.ActiveWindowId,
            stackId,
            FindOwningModalId(navigationPage),
            ReferenceEquals(ResolveTopNavigationPage(CurrentPage), navigationPage),
            knownPages,
            remainingPages);
    }

    private async Task<SuppressedNavigationPopFold> FoldSuppressedNavigationPopsAsync(
        NavigationState initialState,
        MauiPresentationTransaction? transaction,
        CancellationToken cancellationToken)
    {
        NavigationState effectiveState = initialState;
        var hadExternalPop = false;
        var logicalStateChanged = false;
        AppRoute? route = null;

        while (_suppressedNavigationPops.Count > 0)
        {
            SuppressedNavigationPop[] pendingPops = _suppressedNavigationPops.Values.ToArray();
            transaction?.RecordNativePops(pendingPops);
            _suppressedNavigationPops.Clear();

            foreach (SuppressedNavigationPop pendingPop in pendingPops)
            {
                cancellationToken.ThrowIfCancellationRequested();
                SuppressedNavigationPopFold popFold = await FoldSuppressedNavigationPopAsync(
                    effectiveState,
                    pendingPop,
                    transaction,
                    cancellationToken);
                effectiveState = popFold.EffectiveState;
                hadExternalPop |= popFold.HadExternalPop;
                if (popFold.LogicalStateChanged)
                {
                    logicalStateChanged = true;
                    route = popFold.Route;
                }
            }
        }

        return new SuppressedNavigationPopFold(
            effectiveState,
            hadExternalPop,
            logicalStateChanged,
            route);
    }

    private async Task<SuppressedNavigationPopFold> FoldSuppressedNavigationPopAsync(
        NavigationState effectiveState,
        SuppressedNavigationPop pendingPop,
        MauiPresentationTransaction? transaction,
        CancellationToken cancellationToken)
    {
        if (!await RetireOrReleaseSuppressedPopPagesAsync(pendingPop, transaction))
            return new SuppressedNavigationPopFold(effectiveState, false, false, null);

        if (!TryResolveCapturedNavigationHost(
                effectiveState,
                pendingPop,
                out WindowNode? window,
                out StackNode? targetStack))
        {
            return new SuppressedNavigationPopFold(effectiveState, true, false, null);
        }

        MauiNavigationStackProjection remainingProjection =
            MauiNavigationStackProjection.Create(pendingPop.RemainingPages);
        if (remainingProjection.Error is { } projectionError)
        {
            WriteSuppressedPopProjectionFailure(projectionError);
            return new SuppressedNavigationPopFold(effectiveState, true, false, null);
        }

        string[] remainingRouteEntryIds = remainingProjection.Segments
            .Select(static segment => segment.RouteEntryId)
            .ToArray();
        string[] targetRouteEntryIds = targetStack.Entries
            .Select(static entry => entry.Id)
            .ToArray();
        bool changesLogicalState = !targetRouteEntryIds.SequenceEqual(
            remainingRouteEntryIds,
            StringComparer.Ordinal);

        WindowNode effectiveWindow = window;
        if (changesLogicalState)
        {
            WindowNode? updatedWindow = UpdateWindowContent(
                window,
                pendingPop.OwnerModalId,
                node => UpdateStackFromNative(node, pendingPop.StackId, remainingRouteEntryIds));
            if (updatedWindow is null)
                return new SuppressedNavigationPopFold(effectiveState, true, false, null);

            effectiveWindow = updatedWindow;
        }

        StackNode? effectiveStack = FindStack(
            effectiveWindow,
            pendingPop.OwnerModalId,
            pendingPop.StackId);
        if (effectiveStack is null)
            return new SuppressedNavigationPopFold(effectiveState, true, false, null);

        await RestoreNavigationStackToPopSnapshotAsync(
            pendingPop,
            effectiveStack,
            cancellationToken);

        return !changesLogicalState
            ? new SuppressedNavigationPopFold(effectiveState, true, false, null)
            : new SuppressedNavigationPopFold(
                effectiveState.ReplaceWindow(effectiveWindow),
                true,
                true,
                FindTopRouteForPresentedNode(effectiveWindow, pendingPop.OwnerModalId));
    }

    private async ValueTask<bool> RetireOrReleaseSuppressedPopPagesAsync(
        SuppressedNavigationPop pendingPop,
        MauiPresentationTransaction? transaction)
    {
        var remainingPages = pendingPop.RemainingPages
            .ToHashSet(ReferenceEqualityComparer.Instance);
        Page[] removedPages = pendingPop.KnownPages
            .Where(page => !remainingPages.Contains(page))
            .Reverse()
            .ToArray();
        if (removedPages.Length == 0 ||
            transaction is not null && removedPages.All(transaction.IsRetired))
        {
            return false;
        }

        if (transaction is not null)
        {
            foreach (Page removedPage in removedPages)
                transaction.Retire(removedPage);
        }
        else
        {
            foreach (Page removedPage in removedPages)
                await ReleaseAndDiagnoseAsync(removedPage);
        }

        return true;
    }

    private bool TryResolveCapturedNavigationHost(
        NavigationState state,
        SuppressedNavigationPop pendingPop,
        out WindowNode window,
        out StackNode targetStack)
    {
        window = null!;
        targetStack = null!;

        if (!_navigationPageStackIds.TryGetValue(
                pendingPop.NavigationPage,
                out string? currentStackId) ||
            !StringComparer.Ordinal.Equals(currentStackId, pendingPop.StackId))
        {
            return false;
        }

        HashSet<Page> livePages = CollectLivePages(CurrentPage);
        if (!livePages.Contains(pendingPop.NavigationPage))
            return false;

        string? currentOwnerModalId = FindOwningModalId(pendingPop.NavigationPage);
        if (!StringComparer.Ordinal.Equals(currentOwnerModalId, pendingPop.OwnerModalId))
            return false;

        WindowNode? capturedWindow = string.IsNullOrWhiteSpace(pendingPop.WindowId)
            ? state.ActiveWindow
            : state.FindWindow(pendingPop.WindowId);
        if (capturedWindow is null)
            return false;

        StackNode? capturedStack = FindStack(
            capturedWindow,
            pendingPop.OwnerModalId,
            pendingPop.StackId);
        if (capturedStack is null)
            return false;

        window = capturedWindow;
        targetStack = capturedStack;
        return true;
    }

    private async Task RestoreNavigationStackToPopSnapshotAsync(
        SuppressedNavigationPop pendingPop,
        StackNode effectiveStack,
        CancellationToken cancellationToken)
    {
        NavigationPage navigationPage = pendingPop.NavigationPage;
        IReadOnlyList<Page> currentStack = navigationPage.Navigation.NavigationStack;
        bool capturedStackIsPrefix = currentStack.Count >= pendingPop.RemainingPages.Count &&
            StackPrefixMatches(currentStack, pendingPop.RemainingPages);

        if (capturedStackIsPrefix && pendingPop.RemainingPages.Count > 0)
        {
            while (navigationPage.Navigation.NavigationStack.Count > pendingPop.RemainingPages.Count)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _activeTransaction?.Retire(navigationPage.Navigation.NavigationStack[^1]);
                Page? removed = await _nativeOperations.PopAsync(navigationPage, animated: false);
                if (removed is null)
                    throw new InvalidOperationException("Native stack pop did not return the removed page.");

                await DetachPageTreeAsync(removed);
            }

            UpdateKnownNavigationPages(navigationPage);
            return;
        }

        await ReconcileNavigationStackAsync(
            navigationPage,
            effectiveStack,
            pendingPop.IsNavigationTarget,
            cancellationToken);
    }

    private void WriteSuppressedPopProjectionFailure(MauiNavigationStackProjectionError error)
    {
        _diagnostics.Write(
            NavigationDiagnosticEventKind.PresentationVerificationFailed,
            LifecycleOperationId(),
            $"Suppressed native navigation pop produced an invalid stack at page index {error.PageIndex}: {error.Message}",
            new Dictionary<string, object?>
            {
                [NavigationDiagnosticDataKeys.PresentationPath] = $"$.nativeStack[{error.PageIndex}]",
                [NavigationDiagnosticDataKeys.PresentationExpected] = "valid route-owned page segment",
                [NavigationDiagnosticDataKeys.PresentationActual] = error.Message
            });
    }

    private void MarkHostBackReconciliationPending(AppRoute? route)
    {
        _hostBackReconciliationPending = true;
        _pendingHostBackRoute = route;
    }

    private void MarkSuppressedNativeChangesPending(
        SuppressedNativeChangeFold nativeFold,
        bool modalDismissalChangedState)
    {
        if (nativeFold.HostBackStateChanged)
            MarkHostBackReconciliationPending(nativeFold.Route);
        if (nativeFold.ModalDismissalStateChanged || modalDismissalChangedState)
            _modalDismissalReconciliationPending = true;
    }

    // A modal whose Disappearing fired but that is still presented may have a dismissal in flight, or may only have
    // been covered or re-pushed. Keep it as a candidate so Window.ModalPopped can still reconcile a real dismissal
    // once the native pop completes. A candidate is not acted on while its page is presented.
    private void DiscardSuppressedNativeChanges()
    {
        _suppressedNavigationPops.Clear();
        _pendingModalDismissals.RemoveWhere(page => !IsModalPresented(page));
    }

    private void ScheduleSuppressedNativeChangeDrain()
    {
        if (!_suppressedNavigationPopDrainQueued &&
            (_suppressedNavigationPops.Count != 0 ||
             _hostBackReconciliationPending ||
             _modalDismissalReconciliationPending ||
             HasDismissedModalCandidate()))
        {
            _suppressedNavigationPopDrainQueued = true;
            if (!QueueNativeCleanupForEpoch(_nativeTreeEpoch, DrainSuppressedNativeChangesAsync))
                _suppressedNavigationPopDrainQueued = false;
        }

        if (!_branchHostSelectionDrainQueued && _pendingBranchHostSelections.Count != 0)
        {
            _branchHostSelectionDrainQueued = true;
            if (!QueueNativeCleanupForEpoch(_nativeTreeEpoch, DrainSuppressedBranchHostSelectionsAsync))
                _branchHostSelectionDrainQueued = false;
        }
    }

    private async Task DrainSuppressedNativeChangesAsync()
    {
        bool publishHostBack = _hostBackReconciliationPending;
        bool publishModalDismissal = _modalDismissalReconciliationPending;
        AppRoute? route = _pendingHostBackRoute;
        _hostBackReconciliationPending = false;
        _modalDismissalReconciliationPending = false;
        _pendingHostBackRoute = null;

        bool previousSuppressReconciliation = _suppressReconciliation;
        _suppressReconciliation = true;
        try
        {
            SuppressedNativeChangeFold nativeFold = await FoldSuppressedNativeChangesAsync(
                _lastState,
                transaction: null,
                LifecycleOperationId(),
                restoreNativeModals: false,
                CancellationToken.None);
            if (nativeFold.HostBackStateChanged)
            {
                VerifyPresentation(nativeFold.EffectiveState, LifecycleOperationId());
                publishHostBack = true;
                route = nativeFold.Route;
            }

            if (nativeFold.HostBackStateChanged || nativeFold.ModalDismissalStateChanged)
                _lastState = nativeFold.EffectiveState;
            publishModalDismissal |= nativeFold.ModalDismissalStateChanged;
        }
        finally
        {
            _suppressReconciliation = previousSuppressReconciliation;
            _suppressedNavigationPopDrainQueued = false;
        }

        // One reconciliation carries every folded change. A modal dismissal names the source when there was one.
        if (!_shutdown.HasStarted && (publishModalDismissal || publishHostBack))
        {
            RequestReconciliation(
                _lastState,
                publishModalDismissal
                    ? NavigationReconciliationSource.ModalDismissed
                    : NavigationReconciliationSource.HostBack,
                publishModalDismissal ? "Native modal dismissal changed." : "Native stack pop changed.",
                route);
        }

        ScheduleSuppressedNativeChangeDrain();
    }

    private async Task<SuppressedNativeChangeFold> FoldSuppressedNativeChangesAsync(
        NavigationState initialState,
        MauiPresentationTransaction? transaction,
        string operationId,
        bool restoreNativeModals,
        CancellationToken cancellationToken)
    {
        NavigationState effectiveState = initialState;
        var hadExternalChange = false;
        var modalDismissalStateChanged = false;
        var hostBackStateChanged = false;
        AppRoute? route = null;

        // Folding can await native work, and the user can dismiss or pop again while it does.
        do
        {
            SuppressedModalDismissalFold dismissalFold = await FoldSuppressedModalDismissalsAsync(
                effectiveState,
                transaction,
                operationId,
                restoreNativeModals,
                cancellationToken);
            effectiveState = dismissalFold.EffectiveState;
            hadExternalChange |= dismissalFold.HadDismissal;
            modalDismissalStateChanged |= dismissalFold.LogicalStateChanged;

            SuppressedNavigationPopFold popFold = await FoldSuppressedNavigationPopsAsync(
                effectiveState,
                transaction,
                cancellationToken);
            effectiveState = popFold.EffectiveState;
            hadExternalChange |= popFold.HadExternalPop;
            if (popFold.LogicalStateChanged)
            {
                hostBackStateChanged = true;
                route = popFold.Route;
            }
        }
        while (_suppressedNavigationPops.Count != 0 || HasDismissedModalCandidate());

        return new SuppressedNativeChangeFold(
            effectiveState,
            hadExternalChange,
            hostBackStateChanged,
            modalDismissalStateChanged,
            route);
    }

    private async Task<SuppressedModalDismissalFold> FoldSuppressedModalDismissalsAsync(
        NavigationState initialState,
        MauiPresentationTransaction? transaction,
        string operationId,
        bool restoreNativeModals,
        CancellationToken cancellationToken)
    {
        NavigationState effectiveState = initialState;
        var hadDismissal = false;
        var logicalStateChanged = false;

        while (TakeDismissedModalPages(transaction) is { Count: > 0 } dismissedPages)
        {
            hadDismissal = true;
            transaction?.RecordNativeDismissals(dismissedPages);
            var dismissedModals = new HashSet<ModalIdentity>();
            foreach (Page dismissedPage in dismissedPages)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (GetModalIdentity(dismissedPage) is { } modal)
                    dismissedModals.Add(modal);

                // The transaction releases the page once the presentation it is folded into commits.
                if (transaction is not null)
                    transaction.Retire(dismissedPage);
                else
                    await ReleaseAndDiagnoseAsync(dismissedPage);
            }

            if (TryRemoveModals(effectiveState, dismissedModals, out NavigationState remainingState))
            {
                effectiveState = remainingState;
                logicalStateChanged = true;
            }

            // A window left with neither a root nor a modal presents nothing, as the empty-window branch of a plan does.
            if (logicalStateChanged &&
                effectiveState.ActiveWindow is null or { Root: null, Modals.Count: 0 })
            {
                await SetCurrentPageAsync(null);
            }
            else if (restoreNativeModals)
            {
                await RestoreNativeModalsAsync(effectiveState, operationId, cancellationToken);
            }
        }

        return new SuppressedModalDismissalFold(effectiveState, hadDismissal, logicalStateChanged);
    }

    private static bool TryRemoveModals(
        NavigationState state,
        IReadOnlySet<ModalIdentity> dismissedModals,
        out NavigationState remainingState)
    {
        remainingState = state;
        if (dismissedModals.Count == 0 || state.ActiveWindow is not { } window)
            return false;

        ModalNode[] remainingModals = window.Modals
            .Where(modal => !dismissedModals.Contains(new ModalIdentity(modal.Id, modal.RouteEntry.Id)))
            .ToArray();
        if (remainingModals.Length == window.Modals.Count)
            return false;

        remainingState = state.ReplaceWindow(window with { Modals = remainingModals });
        return true;
    }

    // Disappearing also fires when another modal covers the page, and it can fire before the page leaves the native
    // modal stack. A candidate counts as dismissed only once it is gone and the presenter did not remove it itself.
    private List<Page> TakeDismissedModalPages(MauiPresentationTransaction? transaction)
    {
        var dismissedPages = new List<Page>();
        foreach (Page page in _pendingModalDismissals.ToArray())
        {
            if (IsModalPresented(page))
                continue;

            _pendingModalDismissals.Remove(page);
            if (_trackedModalPages.Contains(page) && transaction?.IsRetired(page) != true)
                dismissedPages.Add(page);
        }

        return dismissedPages;
    }

    private bool HasDismissedModalCandidate()
    {
        return _pendingModalDismissals.Any(page => !IsModalPresented(page));
    }

    // A dismissal that lands while modals are being applied can leave the native stack short of the folded target.
    private async Task RestoreNativeModalsAsync(
        NavigationState state,
        string operationId,
        CancellationToken cancellationToken)
    {
        if (CurrentPage is not { } root)
            return;

        IReadOnlyList<ModalNode> modals = state.ActiveWindow?.Modals ?? [];
        IReadOnlyList<Page> modalStack = root.Navigation.ModalStack;
        if (modalStack.Count == modals.Count && CommonModalPrefix(modalStack, modals) == modals.Count)
            return;

        await ApplyModalsAsync(root, modals, operationId, cancellationToken);
    }

    private async Task DrainSuppressedBranchHostSelectionsAsync()
    {
        try
        {
            if (_suppressReconciliation || _shutdown.HasStarted)
                return;

            KeyValuePair<IMauiBranchHost, string>[] pendingSelections =
                _pendingBranchHostSelections.ToArray();
            foreach (KeyValuePair<IMauiBranchHost, string> pendingSelection in pendingSelections)
            {
                if (_pendingBranchHostSelections.TryGetValue(pendingSelection.Key, out string? branchId) &&
                    StringComparer.Ordinal.Equals(branchId, pendingSelection.Value))
                {
                    _pendingBranchHostSelections.Remove(pendingSelection.Key);
                    await ReconcileBranchHostSelectionAsync(pendingSelection.Key, branchId);
                }
            }
        }
        finally
        {
            _branchHostSelectionDrainQueued = false;
        }

        ScheduleSuppressedNativeChangeDrain();
    }

    private void OnModalPageDisappearing(object? sender, EventArgs e)
    {
        if (sender is Page page)
            ScheduleModalDismissalReconciliation(page);
    }

    // Every Disappearing is recorded, including one that lands during a presentation: that presentation folds it in
    // before it applies or verifies modals, and the drain folds in anything left once the presenter is idle.
    internal void ScheduleModalDismissalReconciliation(Page page)
    {
        if (_shutdown.HasStarted || !_trackedModalPages.Contains(page))
            return;

        MauiNativeTreeEpoch epoch = EpochFor(page);
        if (!ReferenceEquals(epoch, _nativeTreeEpoch))
            return;

        _pendingModalDismissals.Add(page);
        // The page can still be on the native modal stack when Disappearing fires, so look again on the next turn.
        // If it is still presented, ModalPopped can wake the drain when the pop completes.
        _mainThreadDispatcher.BeginInvoke(() =>
        {
            if (ReferenceEquals(epoch, _nativeTreeEpoch) && epoch.IsOpen && !_shutdown.HasStarted)
                ScheduleSuppressedNativeChangeDrain();
        });
    }

    private bool QueueNativeCleanup(Func<Task> cleanup)
    {
        return QueueNativeCleanupForEpoch(_nativeTreeEpoch, cleanup);
    }

    private bool QueueNativeCleanupForEpoch(MauiNativeTreeEpoch epoch, Func<Task> cleanup)
    {
        if (!ReferenceEquals(epoch, _nativeTreeEpoch) || !epoch.IsOpen)
            return false;
        if (!TryBeginOperation())
            return false;

        _ = RunQueuedNativeCleanupAsync(epoch, cleanup);
        return true;
    }

    private async Task RunQueuedNativeCleanupAsync(MauiNativeTreeEpoch epoch, Func<Task> cleanup)
    {
        var lockTaken = false;
        try
        {
            await _presentationOperationLock.WaitAsync(_shutdownCancellation.Token).ConfigureAwait(false);
            lockTaken = true;
            _shutdownCancellation.Token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(epoch, _nativeTreeEpoch) || !epoch.IsOpen)
                return;
            await _mainThreadDispatcher.InvokeAsync(() => epoch.IsOpen ? cleanup() : Task.CompletedTask);
        }
        catch (OperationCanceledException) when (_shutdown.HasStarted)
        {
            // Shutdown cancels cleanup that has not started mutating native state.
        }
        catch (Exception ex)
        {
            _diagnostics.WriteFailure(
                NavigationDiagnosticEventKind.ReconciliationFailed,
                LifecycleOperationId(),
                "Queued native presentation cleanup failed.",
                ex,
                includeExceptionMessage: true,
                phase: NavigationDiagnosticPhase.Reconciliation);
        }
        finally
        {
            if (lockTaken)
                _presentationOperationLock.Release();

            _shutdown.EndOperation();
        }
    }

    private async ValueTask ReleaseAndDiagnoseAsync(Page page)
    {
        try
        {
            await DetachPageTreeAsync(page);
        }
        catch (Exception ex)
        {
            // Retired pages are released only after the target presentation has been verified. Cleanup is
            // irreversible, so report failures without throwing them into transaction rollback, which could
            // otherwise reattach a page whose handle or scope has already been released.
            WritePageReleaseFailure(page, ex);
        }
    }

    private void WritePageReleaseFailure(Page? page, Exception exception)
    {
        var data = new Dictionary<string, object?>();
        if (page is not null)
            data[NavigationDiagnosticDataKeys.PageType] = page.GetType().FullName;

        _diagnostics.WriteFailure(
            NavigationDiagnosticEventKind.PresentationPageReleaseFailed,
            LifecycleOperationId(),
            "A page could not be fully released.",
            exception,
            data,
            includeExceptionMessage: true);
    }

    private void ReconcileStackFromNative(string stackId, NavigationPage navigationPage)
    {
        var projection = MauiNavigationStackProjection.Create(navigationPage.Navigation.NavigationStack);
        if (projection.Error is { } error)
        {
            _diagnostics.Write(
                NavigationDiagnosticEventKind.PresentationVerificationFailed,
                LifecycleOperationId(),
                $"Native navigation stack is invalid at page index {error.PageIndex}: {error.Message}",
                new Dictionary<string, object?>
                {
                    [NavigationDiagnosticDataKeys.PresentationPath] = $"$.nativeStack[{error.PageIndex}]",
                    [NavigationDiagnosticDataKeys.PresentationExpected] = "valid route-owned page segment",
                    [NavigationDiagnosticDataKeys.PresentationActual] = error.Message
                });
            return;
        }

        var remainingRouteEntryIds = projection.Segments
            .Select(static segment => segment.RouteEntryId)
            .ToArray();
        var ownerModalId = FindOwningModalId(navigationPage);
        var currentRouteEntryIds = FindStack(
                _lastState.ActiveWindow,
                ownerModalId,
                stackId)?
            .Entries
            .Select(static entry => entry.Id)
            .ToArray();
        if (currentRouteEntryIds is not null &&
            currentRouteEntryIds.SequenceEqual(remainingRouteEntryIds, StringComparer.Ordinal))
        {
            return;
        }

        var updatedWindow = UpdateWindowForPresentedNode(
            navigationPage,
            node => UpdateStackFromNative(node, stackId, remainingRouteEntryIds));
        if (updatedWindow is null)
        {
            return;
        }

        var updatedState = _lastState.ReplaceWindow(updatedWindow);
        var route = FindTopRouteForPresentedNode(updatedWindow, ownerModalId);
        RequestReconciliation(updatedState, NavigationReconciliationSource.HostBack, "Native stack pop changed.", route);
    }

    private static StackNode? FindStack(WindowNode? window, string? ownerModalId, string stackId)
    {
        if (window is null)
        {
            return null;
        }

        NavigationNode? content;
        if (string.IsNullOrWhiteSpace(ownerModalId))
        {
            content = window.Root;
        }
        else
        {
            content = window.Modals
                .FirstOrDefault(modal => StringComparer.Ordinal.Equals(modal.Id, ownerModalId))?
                .Content;
        }

        return content is null ? null : FindStack(content, stackId);
    }

    private static StackNode? FindStack(NavigationNode node, string stackId)
    {
        return node switch
        {
            StackNode stack when StringComparer.Ordinal.Equals(stack.Id, stackId) => stack,
            BranchHostNode branchHost => FindStack(branchHost, stackId),
            ModalNode modal when modal.Content is not null => FindStack(modal.Content, stackId),
            _ => null
        };
    }

    private static StackNode? FindStack(BranchHostNode branchHost, string stackId)
    {
        foreach (NavigationBranch branch in branchHost.Branches)
        {
            if (FindStack(branch.Content, stackId) is { } stack)
                return stack;
        }

        return null;
    }

    private WindowNode? UpdateWindowForPresentedNode(
        Page ownerPage,
        Func<NavigationNode, NavigationNode?> update)
    {
        var window = _lastState.ActiveWindow;
        if (window is null)
        {
            return null;
        }

        return UpdateWindowContent(window, FindOwningModalId(ownerPage), update);
    }

    private static WindowNode? UpdateWindowContent(
        WindowNode window,
        string? ownerModalId,
        Func<NavigationNode, NavigationNode?> update)
    {
        if (string.IsNullOrWhiteSpace(ownerModalId))
        {
            var updatedRoot = window.Root is null ? null : update(window.Root);
            return updatedRoot is null ? null : window with { Root = updatedRoot };
        }

        var updatedModals = window.Modals.ToArray();
        for (var i = 0; i < updatedModals.Length; i++)
        {
            if (!StringComparer.Ordinal.Equals(updatedModals[i].Id, ownerModalId))
            {
                continue;
            }

            if (updatedModals[i].Content is null)
            {
                return null;
            }

            var updatedContent = update(updatedModals[i].Content!);
            if (updatedContent is null)
            {
                return null;
            }

            updatedModals[i] = updatedModals[i] with { Content = updatedContent };
            return window with { Modals = updatedModals };
        }

        return null;
    }

    private string? FindOwningModalId(Page page)
    {
        var modalId = GetModalId(page);
        if (!string.IsNullOrWhiteSpace(modalId))
        {
            return modalId;
        }

        var root = CurrentPage ?? _attachedWindow?.Page;
        if (root is null)
        {
            return null;
        }

        foreach (var modalPage in root.Navigation.ModalStack.Reverse())
        {
            var candidateModalId = GetModalId(modalPage);
            if (string.IsNullOrWhiteSpace(candidateModalId))
            {
                continue;
            }

            if (ContainsPageInStructuralTree(modalPage, page))
            {
                return candidateModalId;
            }
        }

        return null;
    }

    private bool ContainsPageInStructuralTree(Page root, Page target)
    {
        if (ReferenceEquals(root, target))
        {
            return true;
        }

        return root switch
        {
            _ when _branchHostPages.TryGetValue(root, out IMauiBranchHost? host) => host.Branches.Any(branch =>
                ContainsPageInStructuralTree(branch.Page, target)),
            NavigationPage navigationPage => navigationPage.Navigation.NavigationStack.Any(page => ContainsPageInStructuralTree(page, target)),
            _ => false
        };
    }

    private static AppRoute? FindTopRouteForPresentedNode(WindowNode window, string? ownerModalId)
    {
        if (!string.IsNullOrWhiteSpace(ownerModalId))
        {
            var modal = window.Modals.FirstOrDefault(candidate => StringComparer.Ordinal.Equals(candidate.Id, ownerModalId));
            if (modal is not null)
            {
                return modal.Content is null
                    ? modal.RouteEntry.Route
                    : PresentedRouteTraversal.FindTopRoute(modal.Content) ?? modal.RouteEntry.Route;
            }
        }

        return window.Root is null ? null : PresentedRouteTraversal.FindTopRoute(window.Root);
    }

    private void RequestReconciliation(
        NavigationState state,
        NavigationReconciliationSource source,
        string reason,
        AppRoute? route = null)
    {
        NavigationState baseState = _routerState;
        _lastState = state;
        _routerState = state;
        ReconciliationRequested?.Invoke(
            this,
            new NavigationReconciliationRequestedEventArgs(
                new NavigationReconciliation(baseState, state, source, route, reason)));
    }

    private static NavigationNode? UpdateBranchHostSelection(NavigationNode node, string branchHostId, string selectedBranchId)
    {
        return node switch
        {
            BranchHostNode branchHost when StringComparer.Ordinal.Equals(branchHost.Id, branchHostId) =>
                branchHost.Branches.Any(branch => StringComparer.Ordinal.Equals(branch.Id, selectedBranchId))
                    ? branchHost with { SelectedBranchId = selectedBranchId }
                    : null,
            BranchHostNode branchHost => UpdateSelectedBranch(branchHost, child => UpdateBranchHostSelection(child, branchHostId, selectedBranchId)),
            ModalNode modal when modal.Content is not null =>
                UpdateBranchHostSelection(modal.Content, branchHostId, selectedBranchId) is { } updated
                    ? modal with { Content = updated }
                    : null,
            _ => null
        };
    }

    private static NavigationNode? UpdateStackFromNative(
        NavigationNode node,
        string stackId,
        IReadOnlyList<string> remainingRouteEntryIds)
    {
        return node switch
        {
            StackNode stack when StringComparer.Ordinal.Equals(stack.Id, stackId) =>
                UpdateStackEntriesFromNative(stack, remainingRouteEntryIds),
            BranchHostNode branchHost => UpdateBranchContainingStack(
                branchHost,
                stackId,
                remainingRouteEntryIds),
            ModalNode modal when modal.Content is not null =>
                UpdateStackFromNative(modal.Content, stackId, remainingRouteEntryIds) is { } updated
                    ? modal with { Content = updated }
                    : null,
            _ => null
        };
    }

    private static BranchHostNode? UpdateBranchContainingStack(
        BranchHostNode branchHost,
        string stackId,
        IReadOnlyList<string> remainingRouteEntryIds)
    {
        foreach (NavigationBranch branch in branchHost.Branches)
        {
            NavigationNode? updatedContent = UpdateStackFromNative(
                branch.Content,
                stackId,
                remainingRouteEntryIds);
            if (updatedContent is not null)
                return branchHost.ReplaceBranch(branch with { Content = updatedContent });
        }

        return null;
    }

    private static StackNode? UpdateStackEntriesFromNative(
        StackNode stack,
        IReadOnlyList<string> remainingRouteEntryIds)
    {
        if (remainingRouteEntryIds.Count == 0)
        {
            return stack.Entries.Count == 0
                ? stack
                : stack with { Entries = Array.Empty<RouteEntry>() };
        }

        var updatedEntries = new List<RouteEntry>(remainingRouteEntryIds.Count);
        foreach (var entryId in remainingRouteEntryIds)
        {
            var entry = stack.Entries.FirstOrDefault(candidate => StringComparer.Ordinal.Equals(candidate.Id, entryId));
            if (entry is null)
            {
                return null;
            }

            updatedEntries.Add(entry);
        }

        return stack with { Entries = updatedEntries };
    }

    private static NavigationNode? UpdateSelectedBranch(BranchHostNode branchHost, Func<NavigationNode, NavigationNode?> update)
    {
        var selectedBranch = branchHost.SelectedBranch;
        if (selectedBranch is null)
        {
            return null;
        }

        var updatedContent = update(selectedBranch.Content);
        return updatedContent is null
            ? null
            : branchHost.ReplaceBranch(selectedBranch with { Content = updatedContent });
    }

    private async Task RebuildStateFromScratchAsync(
        NavigationState state,
        string operationId,
        CancellationToken cancellationToken,
        Page? windowPageWhenEmpty = null)
    {
        Page? failedRoot = CurrentPage;
        Page? rebuiltRoot = null;
        NavigationPresentationContext? previousPresentationContext = _activeNavigationPresentationContext;
        _activeNavigationPresentationContext ??= _lastNavigationPresentationContext is { } lastContext
            ? lastContext with { CurrentState = state, OperationId = operationId }
            : throw new InvalidOperationException(
                "Branch-host recovery requires a prior navigation presentation context.");
        var recoveryTransaction = new MauiPresentationTransaction(this);
        _activeTransaction = recoveryTransaction;
        try
        {
            WindowNode? window = state.ActiveWindow;
            if (window is not null && (window.Root is not null || window.Modals.Count > 0))
            {
                rebuiltRoot = window.Root is null
                    ? CreateEmptyPage()
                    : await MaterializeNodeAsync(
                        window.Root,
                        null,
                        operationId,
                        isNavigationTarget: window.Modals.Count == 0,
                        cancellationToken,
                        placement: MauiBranchHostPlacement.WindowRoot);
            }

            cancellationToken.ThrowIfCancellationRequested();
            CurrentPage = rebuiltRoot;
            SetAttachedWindowPage(rebuiltRoot ?? windowPageWhenEmpty);
            if (rebuiltRoot is not null && window is not null)
            {
                // MAUI replays modal pushes queued on a detached root without awaiting them.
                await ApplyModalsAsync(
                    rebuiltRoot,
                    window.Modals,
                    operationId,
                    cancellationToken);
            }

            _activeTransaction = null;
            VerifyPresentation(state, operationId);
            await recoveryTransaction.CommitAsync();
            cancellationToken.ThrowIfCancellationRequested();
            _lastState = state;
            RebuildTrackingFromCurrentPage();

            if (!ReferenceEquals(failedRoot, rebuiltRoot) && failedRoot is not null)
                await ReleaseAndDiagnoseAsync(failedRoot);

            InvokeRootPageChanged(rebuiltRoot);
        }
        catch
        {
            _activeTransaction = null;
            if (!_nativeTreeEpoch.IsOpen)
            {
                await recoveryTransaction.DisposeBranchHostUpdatesAsync();
                throw;
            }
            try
            {
                await recoveryTransaction.RollbackAsync();
            }
            catch
            {
                // Preserve the original recovery failure; created pages are still released below.
            }

            await recoveryTransaction.ReleaseCreatedPagesAsync();

            throw;
        }
        finally
        {
            _activeNavigationPresentationContext = previousPresentationContext;
        }
    }

    private HashSet<Page> CollectLivePages(Page? root)
    {
        var pages = new HashSet<Page>(ReferenceEqualityComparer.Instance);
        if (root is null)
            return pages;

        CollectStructuralPages(root, pages);
        foreach (Page modal in root.Navigation.ModalStack)
            CollectStructuralPages(modal, pages);
        return pages;
    }

    private void CollectStructuralPages(Page page, HashSet<Page> pages)
    {
        if (!pages.Add(page))
            return;

        if (_branchHostPages.TryGetValue(page, out IMauiBranchHost? host))
        {
            foreach (MauiBranchHostBranch branch in host.Branches)
                CollectStructuralPages(branch.Page, pages);
            return;
        }

        switch (page)
        {
            case NavigationPage navigationPage:
                foreach (Page child in navigationPage.Navigation.NavigationStack)
                    CollectStructuralPages(child, pages);
                break;
        }
    }

    private void RebuildTrackingFromCurrentPage()
    {
        foreach (NavigationPage navigationPage in _navigationPageStackIds.Keys.ToArray())
            UntrackNavigationPage(navigationPage);
        foreach (IMauiBranchHost host in new HashSet<IMauiBranchHost>(
                     _branchHostPages.Values,
                     ReferenceEqualityComparer.Instance).ToArray())
            UntrackBranchHost(host);
        // Untracking forgets a pending dismissal candidate. A modal that is tracked again is the same page, and any
        // dismissal it had in flight still is, so it stays a candidate.
        Page[] pendingModalDismissals = _pendingModalDismissals.ToArray();
        foreach (Page modalPage in _trackedModalPages.ToArray())
            UntrackModalPage(modalPage);

        var visited = new HashSet<Page>(ReferenceEqualityComparer.Instance);
        if (CurrentPage is null)
            return;

        TrackStructuralPage(CurrentPage, visited);
        foreach (Page modalPage in CurrentPage.Navigation.ModalStack)
        {
            TrackModalPage(modalPage);
            if (Array.IndexOf(pendingModalDismissals, modalPage) >= 0)
                _pendingModalDismissals.Add(modalPage);
            TrackStructuralPage(modalPage, visited);
        }
    }

    private void TrackStructuralPage(Page page, HashSet<Page> visited)
    {
        if (!visited.Add(page))
            return;

        if (_branchHostPages.TryGetValue(page, out IMauiBranchHost? host))
        {
            TrackBranchHost(host);
            foreach (MauiBranchHostBranch branch in host.Branches)
                TrackStructuralPage(branch.Page, visited);
            return;
        }

        switch (page)
        {
            case NavigationPage navigationPage:
                if (GetHostId(navigationPage) is { } stackId)
                    TrackNavigationPage(navigationPage, stackId);
                foreach (Page child in navigationPage.Navigation.NavigationStack)
                    TrackStructuralPage(child, visited);
                break;
        }
    }

    private static Dictionary<string, RouteEntry> CreateRouteEntryMap(NavigationState state)
    {
        var result = new Dictionary<string, RouteEntry>(StringComparer.Ordinal);
        foreach (WindowNode window in state.Windows)
        {
            if (window.Root is not null)
                AddRouteEntries(window.Root, result);
            foreach (ModalNode modal in window.Modals)
                AddRouteEntries(modal, result);
        }

        return result;
    }

    private static void AddRouteEntries(NavigationNode node, Dictionary<string, RouteEntry> result)
    {
        switch (node)
        {
            case StackNode stack:
                foreach (RouteEntry entry in stack.Entries)
                    result[entry.Id] = entry;
                break;
            case BranchHostNode branchHost:
                foreach (NavigationBranch branch in branchHost.Branches)
                    AddRouteEntries(branch.Content, result);
                break;
            case ModalNode modal:
                result[modal.RouteEntry.Id] = modal.RouteEntry;
                if (modal.Content is not null)
                    AddRouteEntries(modal.Content, result);
                break;
        }
    }

    private void VerifyPresentation(NavigationState targetState, string operationId)
    {
        var mismatch = _presentationVerifier.Verify(new MauiPresentationVerificationContext(
            targetState,
            CurrentPage,
            _attachedWindow,
            _presentationOptions,
            _branchHostPages));
        if (mismatch is null)
        {
            return;
        }

        var data = new Dictionary<string, object?>
        {
            [NavigationDiagnosticDataKeys.PresentationPath] = mismatch.Path,
            [NavigationDiagnosticDataKeys.PresentationExpected] = mismatch.Expected,
            [NavigationDiagnosticDataKeys.PresentationActual] = mismatch.Actual
        };
        AddIfPresent(data, NavigationDiagnosticDataKeys.WindowId, targetState.ActiveWindowId);
        _diagnostics.Write(
            NavigationDiagnosticEventKind.PresentationVerificationFailed,
            operationId,
            $"Presentation verification failed at '{mismatch.Path}'.",
            data);

        throw new InvalidOperationException(
            $"Presentation verification failed at '{mismatch.Path}'. Expected '{mismatch.Expected}', actual '{mismatch.Actual}'.");
    }

    private void WritePageLifecycle(
        NavigationDiagnosticEventKind kind,
        Page page,
        string message,
        string? handlerName = null)
    {
        _diagnostics.WriteLazy(
            kind,
            LifecycleOperationId(),
            message,
            (page, handlerName),
            static state => PageDiagnosticData(state.page, state.handlerName));
    }

    private void WriteHandlerLifecycle(
        NavigationDiagnosticEventKind kind,
        Page page,
        string handlerName,
        string message)
    {
        WritePageLifecycle(kind, page, message, handlerName);
    }

    private static Dictionary<string, object?> PageDiagnosticData(Page page, string? handlerName)
    {
        var data = new Dictionary<string, object?>
        {
            [NavigationDiagnosticDataKeys.PageType] = page.GetType().FullName
        };

        AddIfPresent(data, NavigationDiagnosticDataKeys.HostId, GetHostId(page));
        AddIfPresent(data, NavigationDiagnosticDataKeys.BranchId, GetBranchId(page));
        AddIfPresent(data, NavigationDiagnosticDataKeys.RouteEntryId, GetRouteEntryId(page));
        AddIfPresent(
            data,
            NavigationDiagnosticDataKeys.PresentationOwnerRouteEntryId,
            GetPresentationOwnerRouteEntryId(page));
        AddIfPresent(data, NavigationDiagnosticDataKeys.PresentationPageKey, GetPresentationPageKey(page));
        AddIfPresent(data, NavigationDiagnosticDataKeys.ModalId, GetModalId(page));
        if (handlerName is not null)
            data[NavigationDiagnosticDataKeys.HandlerName] = handlerName;

        return data;
    }

    private static void AddIfPresent(Dictionary<string, object?> data, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            data[key] = value;
        }
    }

    private string LifecycleOperationId()
    {
        if (!string.IsNullOrWhiteSpace(_activeOperationId))
        {
            return _activeOperationId;
        }

        if (string.IsNullOrWhiteSpace(_lifecycleOperationId))
        {
            _lifecycleOperationId = CreateOperationId();
        }

        return _lifecycleOperationId;
    }

    private static string CreateOperationId()
    {
        return Guid.NewGuid().ToString("N");
    }

    private static void SetHostId(BindableObject bindableObject, string id)
    {
        MauiPresentationMetadata.SetHostId(bindableObject, id);
    }

    private static string? GetHostId(BindableObject? bindableObject)
    {
        return MauiPresentationMetadata.GetHostId(bindableObject);
    }

    private static void SetBranchId(BindableObject bindableObject, string id)
    {
        MauiPresentationMetadata.SetBranchId(bindableObject, id);
    }

    private static string? GetBranchId(BindableObject? bindableObject)
    {
        return MauiPresentationMetadata.GetBranchId(bindableObject);
    }

    private static void SetRouteEntryId(BindableObject bindableObject, string id)
    {
        MauiPresentationMetadata.SetRouteEntryId(bindableObject, id);
    }

    private static string? GetRouteEntryId(BindableObject? bindableObject)
    {
        return MauiPresentationMetadata.GetRouteEntryId(bindableObject);
    }

    private static ModalIdentity? GetModalIdentity(Page page)
    {
        return GetModalId(page) is { } id && MauiPresentationMetadata.GetModalRouteEntryId(page) is { } routeEntryId
            ? new ModalIdentity(id, routeEntryId)
            : null;
    }

    private static string? GetModalId(BindableObject? bindableObject)
    {
        return MauiPresentationMetadata.GetModalId(bindableObject);
    }

    private static void SetPresentationOwnerRouteEntryId(BindableObject bindableObject, string? id)
    {
        MauiPresentationMetadata.SetPresentationOwnerRouteEntryId(bindableObject, id);
    }

    private static string? GetPresentationOwnerRouteEntryId(BindableObject? bindableObject)
    {
        return MauiPresentationMetadata.GetPresentationOwnerRouteEntryId(bindableObject);
    }

    private static void SetPresentationPageKey(BindableObject bindableObject, string? key)
    {
        MauiPresentationMetadata.SetPresentationPageKey(bindableObject, key);
    }

    private static string? GetPresentationPageKey(BindableObject? bindableObject)
    {
        return MauiPresentationMetadata.GetPresentationPageKey(bindableObject);
    }

    private static bool IsPresentationPage(BindableObject bindableObject)
    {
        return !string.IsNullOrWhiteSpace(GetPresentationOwnerRouteEntryId(bindableObject)) ||
               !string.IsNullOrWhiteSpace(GetPresentationPageKey(bindableObject));
    }

    private void ThrowIfUnavailable()
    {
        lock (_shutdown.Gate)
        {
            if (_shutdown.HasStarted)
                throw new ObjectDisposedException(nameof(MauiNavigationPresenter));
            if (_consistencyFailure is not null)
                throw _consistencyFailure;
        }
    }

    private void BeginOperation()
    {
        lock (_shutdown.Gate)
        {
            if (!_shutdown.HasStarted && _consistencyFailure is not null)
                throw _consistencyFailure;
            if (!_shutdown.TryBeginOperation())
                throw new ObjectDisposedException(nameof(MauiNavigationPresenter));
        }
    }

    private bool TryBeginOperation()
    {
        lock (_shutdown.Gate)
        {
            return _consistencyFailure is null && _shutdown.TryBeginOperation();
        }
    }

    private CancellationToken CreateNativeOperationCancellation(
        CancellationToken callerCancellation,
        out CancellationTokenSource? linkedCancellation)
    {
        if (!_nativeTreeEpoch.IsOpen)
            throw new InvalidOperationException("Route-owned pages require an attached MAUI window.");

        linkedCancellation = callerCancellation.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(
                callerCancellation,
                _shutdownCancellation.Token,
                _nativeTreeEpoch.CancellationToken)
            : CancellationTokenSource.CreateLinkedTokenSource(
                _shutdownCancellation.Token,
                _nativeTreeEpoch.CancellationToken);
        return linkedCancellation.Token;
    }

    private CancellationToken CreateHostOperationCancellation(
        CancellationToken callerCancellation,
        out CancellationTokenSource? linkedCancellation)
    {
        if (!callerCancellation.CanBeCanceled)
        {
            linkedCancellation = null;
            return _shutdownCancellation.Token;
        }

        linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            callerCancellation,
            _shutdownCancellation.Token);
        return linkedCancellation.Token;
    }

    private void RegisterPage(Page page)
    {
        if (_pageEpochs.TryGetValue(page, out MauiNativeTreeEpoch? existing))
        {
            if (ReferenceEquals(existing, _nativeTreeEpoch))
                return;

            throw new InvalidOperationException("A MAUI page cannot belong to more than one native-tree epoch.");
        }

        _nativeTreeEpoch.Register(page);
        try
        {
            _pageEpochs.Add(page, _nativeTreeEpoch);
        }
        catch
        {
            _nativeTreeEpoch.Forget(page);
            throw;
        }
    }

    private void ForgetPage(Page page)
    {
        if (_pageEpochs.TryGetValue(page, out MauiNativeTreeEpoch? epoch))
            epoch.Forget(page);
        _pageEpochs.Remove(page);
    }

    private void RegisterWindow(Window window)
    {
        if (_windowEpochs.TryGetValue(window, out MauiNativeTreeEpoch? existing))
        {
            if (ReferenceEquals(existing, _nativeTreeEpoch))
                return;

            throw new InvalidOperationException("A MAUI window cannot belong to more than one native-tree epoch.");
        }

        _nativeTreeEpoch.Register(window);
        try
        {
            _windowEpochs.Add(window, _nativeTreeEpoch);
        }
        catch
        {
            _nativeTreeEpoch.Forget(window);
            throw;
        }
    }

    private void ForgetWindow(Window window)
    {
        if (_windowEpochs.TryGetValue(window, out MauiNativeTreeEpoch? epoch))
            epoch.Forget(window);
        _windowEpochs.Remove(window);
    }

    private MauiNativeTreeEpoch EpochFor(Page page)
    {
        return _pageEpochs.TryGetValue(page, out MauiNativeTreeEpoch? epoch)
            ? epoch
            : throw new MauiNativeTreeInvalidatedException();
    }

    private bool CanMutatePage(Page page)
    {
        return _pageEpochs.TryGetValue(page, out MauiNativeTreeEpoch? epoch) &&
               ReferenceEquals(epoch, _nativeTreeEpoch) &&
               epoch.Owns(page);
    }

    private bool CanMutateWindow(Window window)
    {
        return _windowEpochs.TryGetValue(window, out MauiNativeTreeEpoch? epoch) &&
               ReferenceEquals(epoch, _nativeTreeEpoch) &&
               epoch.Owns(window);
    }

    // The managed window can span native trees and presenters. These handlers retain only its lifecycle state.
    private sealed class WindowLifetime
    {
        public WindowLifetime(Window window)
        {
            window.Created += HandleCreated;
            window.Destroying += HandleDestroying;
        }

        public bool IsWaitingForRecreation { get; private set; }

        private void HandleCreated(object? sender, EventArgs e) => IsWaitingForRecreation = false;

        private void HandleDestroying(object? sender, EventArgs e) => IsWaitingForRecreation = true;
    }

    private readonly record struct ModalIdentity(string Id, string RouteEntryId);

    private sealed class MauiPresentationTransaction
    {
        private readonly MauiNavigationPresenter _presenter;
        private readonly Page? _previousCurrentPage;
        private readonly Window? _previousAttachedWindow;
        private readonly Page? _previousWindowPage;
        private readonly Page[] _previousModals;
        private readonly Dictionary<Page, ModalIdentity> _dismissedModals = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<Page> _poppedPages = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<NavigationPage, HashSet<string>> _poppedEntriesByStack =
            new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<NavigationPage, NavigationStackSnapshot> _navigationStacks =
            new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<Page, PageSnapshot> _pageSnapshots =
            new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<Page, RouteEntry> _updatedPages =
            new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<string, RouteEntry> _previousEntries;
        private readonly List<IMauiBranchHostUpdate> _branchHostUpdates = [];
        private readonly HashSet<Page> _createdPages = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<Page> _retiredPages = new(ReferenceEqualityComparer.Instance);
        private bool _rootChanged;
        private bool _branchHostUpdatesFinalized;

        public MauiPresentationTransaction(MauiNavigationPresenter presenter)
        {
            _presenter = presenter;
            PreviousState = presenter._lastState;
            _previousCurrentPage = presenter.CurrentPage;
            _previousAttachedWindow = presenter._attachedWindow;
            _previousWindowPage = _previousAttachedWindow?.Page;
            _previousModals = _previousCurrentPage?.Navigation.ModalStack.ToArray() ?? [];
            foreach (Page page in presenter._pendingModalDismissals)
                if (presenter._trackedModalPages.Contains(page) && !presenter.IsModalPresented(page) &&
                    GetModalIdentity(page) is { } modal)
                    _dismissedModals.Add(page, modal);

            RollbackChanges = new(PreviousState, false, false, false, null);
            _previousEntries = CreateRouteEntryMap(PreviousState);

            var visited = new HashSet<Page>(ReferenceEqualityComparer.Instance);
            if (_previousCurrentPage is not null)
                CapturePage(_previousCurrentPage, visited, ownerModalId: null);
            foreach (Page modal in _previousModals)
                CapturePage(modal, visited, GetModalId(modal));
            RecordNativePopsPendingAtStart();
        }

        public NavigationState PreviousState { get; }

        public SuppressedNativeChangeFold RollbackChanges { get; private set; }

        public Page? WindowPageForEmptyRecovery =>
            _previousCurrentPage is null && ReferenceEquals(_previousAttachedWindow, _presenter._attachedWindow)
                ? _previousWindowPage
                : null;

        public void TrackCreated(Page page) => _createdPages.Add(page);

        public void TrackBranchHostUpdate(IMauiBranchHostUpdate update)
        {
            ArgumentNullException.ThrowIfNull(update);
            if (_branchHostUpdatesFinalized)
                throw new InvalidOperationException("Cannot track a branch-host update after transaction completion.");

            _branchHostUpdates.Add(update);
        }

        public void Retire(Page page) => _retiredPages.Add(page);

        public bool IsRetired(Page page) => _retiredPages.Contains(page);

        public void RecordNativeDismissals(IEnumerable<Page> pages)
        {
            foreach (Page page in pages)
                if (_pageSnapshots.TryGetValue(page, out PageSnapshot? snapshot) &&
                    snapshot.ModalId is { } modalId && snapshot.ModalRouteEntryId is { } routeEntryId)
                    _dismissedModals.TryAdd(page, new ModalIdentity(modalId, routeEntryId));
        }

        private void RecordNativePopsPendingAtStart()
        {
            foreach (SuppressedNavigationPop pop in _presenter._suppressedNavigationPops.Values)
            {
                if (!_navigationStacks.TryGetValue(pop.NavigationPage, out NavigationStackSnapshot? snapshot) ||
                    !_presenter.TryResolveCapturedNavigationHost(PreviousState, pop, out WindowNode window, out _) ||
                    !ReferenceEquals(window, PreviousState.ActiveWindow))
                {
                    continue;
                }

                // A committed pop can already be missing from the native snapshot while still in PreviousState.
                foreach (Page page in pop.KnownPages)
                {
                    if (pop.RemainingPages.Contains(page, ReferenceEqualityComparer.Instance) ||
                        _pageSnapshots.ContainsKey(page))
                    {
                        continue;
                    }

                    string? entryId = GetRouteEntryId(page);
                    if (entryId is not null && snapshot.Pages.Any(livePage =>
                            StringComparer.Ordinal.Equals(_pageSnapshots[livePage].RouteEntryId, entryId)))
                    {
                        // The route entry is now represented by a different page in this stack.
                        entryId = null;
                    }

                    RecordNativePop(pop.NavigationPage, page, entryId);
                }
            }
        }

        public void RecordNativePops(IEnumerable<SuppressedNavigationPop> pendingPops)
        {
            foreach (SuppressedNavigationPop pop in pendingPops)
            {
                if (!_navigationStacks.TryGetValue(pop.NavigationPage, out NavigationStackSnapshot? snapshot))
                    continue;

                foreach (Page page in pop.KnownPages)
                    if (!IsRetired(page) &&
                        snapshot.Pages.Contains(page, ReferenceEqualityComparer.Instance) &&
                        !pop.RemainingPages.Contains(page, ReferenceEqualityComparer.Instance))
                        RecordNativePop(pop.NavigationPage, page, _pageSnapshots[page].RouteEntryId);
            }
        }

        private void RecordNativePop(NavigationPage navigationPage, Page page, string? entryId)
        {
            _poppedPages.Add(page);
            if (entryId is null)
                return;

            if (!_poppedEntriesByStack.TryGetValue(navigationPage, out HashSet<string>? entries))
                _poppedEntriesByStack.Add(navigationPage, entries = new HashSet<string>(StringComparer.Ordinal));
            entries.Add(entryId);
        }

        private SuppressedNativeChangeFold GetRollbackChanges(IReadOnlySet<ModalIdentity> dismissedModals)
        {
            bool modalChanged = TryRemoveModals(PreviousState, dismissedModals, out NavigationState state);
            WindowNode? window = state.ActiveWindow;
            bool stackChanged = false;
            AppRoute? route = null;

            if (window is not null)
            {
                foreach ((NavigationPage navigationPage, NavigationStackSnapshot snapshot) in _navigationStacks)
                {
                    if (!_poppedEntriesByStack.TryGetValue(navigationPage, out HashSet<string>? poppedEntryIds) ||
                        _pageSnapshots[navigationPage].HostId is not { } stackId ||
                        FindStack(window, snapshot.OwnerModalId, stackId) is not { } stack)
                    {
                        continue;
                    }

                    string[] remainingEntryIds = stack.Entries
                        .Select(entry => entry.Id)
                        .Where(entryId => !poppedEntryIds.Contains(entryId))
                        .ToArray();
                    if (remainingEntryIds.Length == stack.Entries.Count)
                        continue;

                    WindowNode? updatedWindow = UpdateWindowContent(
                        window,
                        snapshot.OwnerModalId,
                        node => UpdateStackFromNative(node, stackId, remainingEntryIds));
                    if (updatedWindow is not null)
                    {
                        window = updatedWindow;
                        stackChanged = true;
                        route = FindTopRouteForPresentedNode(window, snapshot.OwnerModalId);
                    }
                }

                if (stackChanged)
                    state = state.ReplaceWindow(window);
            }

            return new SuppressedNativeChangeFold(state, modalChanged || stackChanged, stackChanged, modalChanged, route);
        }

        public void RecordRootChange() => _rootChanged = true;

        public void RecordUpdate(Page page)
        {
            if (_updatedPages.ContainsKey(page))
                return;

            string? entryId = GetRouteEntryId(page);
            if (entryId is not null && _previousEntries.TryGetValue(entryId, out RouteEntry? entry))
                _updatedPages.Add(page, entry);
        }

        public async ValueTask CommitAsync()
        {
            if (!_branchHostUpdatesFinalized)
            {
                try
                {
                    foreach (IMauiBranchHostUpdate update in _branchHostUpdates)
                    {
                        if (!_presenter._nativeTreeEpoch.IsOpen)
                            break;
                        await update.CommitAsync(_presenter._nativeTreeEpoch.CancellationToken);
                    }
                }
                catch (Exception) when (!_presenter._nativeTreeEpoch.IsOpen)
                {
                    // The logical commit point was reached before this host disappeared.
                }

                await DisposeBranchHostUpdatesAsync();
            }

            if (!_presenter._nativeTreeEpoch.IsOpen)
                return;

            HashSet<Page> livePages = _presenter.CollectLivePages(_presenter.CurrentPage);
            var releaseCandidates = new HashSet<Page>(_retiredPages, ReferenceEqualityComparer.Instance);
            foreach (Page createdPage in _createdPages)
                if (!livePages.Contains(createdPage))
                    releaseCandidates.Add(createdPage);

            foreach (Page page in releaseCandidates)
                if (_presenter._nativeTreeEpoch.IsOpen && !livePages.Contains(page))
                    await _presenter.ReleaseAndDiagnoseAsync(page);

            if (_rootChanged)
                _presenter.InvokeRootPageChanged(_presenter.CurrentPage);
        }

        public async ValueTask DismissModalsOnReplacementRootAsync()
        {
            if (_presenter.CurrentPage is not { } host || ReferenceEquals(host, _previousCurrentPage))
                return;

            while (host.Navigation.ModalStack is [.., Page modal] && _createdPages.Contains(modal))
                await PopModalForRollbackAsync(host);

            if (host.Navigation.ModalStack.Any(_createdPages.Contains))
                throw new InvalidOperationException("Modal rollback is blocked by a page outside the presentation transaction.");
        }

        private async Task PopModalForRollbackAsync(Page host)
        {
            int previousCount = host.Navigation.ModalStack.Count;
            await _presenter._nativeOperations.PopModalAsync(host, animated: false);
            if (host.Navigation.ModalStack.Count >= previousCount)
                throw new InvalidOperationException("Modal rollback did not remove a page.");
        }

        public async ValueTask RollbackAsync()
        {
            // The fold records changes it consumes. Capture any remainder before rollback mutates the native stacks.
            RecordNativeDismissals(_presenter.TakeDismissedModalPages(this));
            RecordNativePops(_presenter._suppressedNavigationPops.Values);
            RollbackChanges = GetRollbackChanges(_dismissedModals.Values.ToHashSet());
            HashSet<string> dismissedModalIds = _previousModals
                .Where(_dismissedModals.ContainsKey)
                .Select(page => _dismissedModals[page].Id)
                .ToHashSet(StringComparer.Ordinal);
            bool clearRootHost = RollbackChanges.ModalDismissalStateChanged &&
                RollbackChanges.EffectiveState.ActiveWindow is { Root: null, Modals.Count: 0 };

            Exception? structuralRollbackFailure = null;
            try
            {
                if (!ReferenceEquals(_presenter._attachedWindow, _previousAttachedWindow))
                {
                    throw new InvalidOperationException(
                        "The attached MAUI window changed during a serialized presentation transaction.");
                }

                // Replacing Window.Page can clear MAUI's logical modal stack before native dismissal finishes.
                await DismissModalsOnReplacementRootAsync();
                _presenter.CurrentPage = _previousCurrentPage;
                if (_previousAttachedWindow is not null)
                    _presenter._nativeOperations.SetWindowPage(
                        _previousAttachedWindow,
                        _previousWindowPage);

                foreach ((NavigationPage navigationPage, NavigationStackSnapshot snapshot) in _navigationStacks)
                {
                    if (snapshot.OwnerModalId is { } ownerModalId && dismissedModalIds.Contains(ownerModalId))
                        continue;

                    Page[] pages = snapshot.Pages;
                    while (navigationPage.Navigation.NavigationStack.Count > 1)
                    {
                        int previousCount = navigationPage.Navigation.NavigationStack.Count;
                        await _presenter._nativeOperations.PopAsync(navigationPage, animated: false);
                        if (navigationPage.Navigation.NavigationStack.Count >= previousCount)
                            throw new InvalidOperationException("Native stack rollback did not remove a page.");
                    }

                    if (pages.Length == 0)
                        continue;
                    if (navigationPage.Navigation.NavigationStack.Count != 1 ||
                        !ReferenceEquals(navigationPage.Navigation.NavigationStack[0], pages[0]))
                    {
                        throw new InvalidOperationException("Native stack rollback could not restore its original root page.");
                    }

                    for (var index = 1; index < pages.Length; index++)
                        if (!_poppedPages.Contains(pages[index]))
                            await _presenter._nativeOperations.PushAsync(navigationPage, pages[index], animated: false);
                }

                if (_previousCurrentPage is not null)
                {
                    while (_previousCurrentPage.Navigation.ModalStack.Count > 0)
                        await PopModalForRollbackAsync(_previousCurrentPage);

                    foreach (Page modal in _previousModals)
                        if (!_dismissedModals.ContainsKey(modal))
                            await _presenter._nativeOperations.PushModalAsync(
                                _previousCurrentPage,
                                modal,
                                animated: false);
                }

                if (clearRootHost)
                {
                    _presenter.CurrentPage = null;
                    _presenter.SetAttachedWindowPage(null);
                }

                foreach ((Page page, RouteEntry entry) in _updatedPages)
                {
                    if (_poppedPages.Contains(page) || _dismissedModals.ContainsKey(page))
                        continue;

                    SetRouteEntryId(page, entry.Id);
                    await _presenter._pageFactory.UpdatePageAsync(
                        page,
                        entry,
                        new MauiRoutePageUpdateContext(MauiRoutePageReuseKind.NonTargetReuse),
                        CancellationToken.None);
                }
            }
            catch (Exception ex)
            {
                structuralRollbackFailure = ex;
            }

            Exception? branchHostRollbackFailure = null;
            if (!_branchHostUpdatesFinalized)
            {
                for (var index = _branchHostUpdates.Count - 1; index >= 0; index--)
                {
                    try
                    {
                        await _branchHostUpdates[index].RollbackAsync();
                    }
                    catch (Exception ex)
                    {
                        branchHostRollbackFailure ??= ex;
                    }
                }

                try
                {
                    await DisposeBranchHostUpdatesAsync();
                }
                catch (Exception ex)
                {
                    branchHostRollbackFailure ??= ex;
                }
            }

            foreach ((Page page, PageSnapshot snapshot) in _pageSnapshots)
                snapshot.Restore(page);

            if (structuralRollbackFailure is not null && branchHostRollbackFailure is not null)
            {
                throw new AggregateException(
                    "Structural and branch-host rollback both failed.",
                    structuralRollbackFailure,
                    branchHostRollbackFailure);
            }

            if (structuralRollbackFailure is not null)
                throw structuralRollbackFailure;
            if (branchHostRollbackFailure is not null)
                throw branchHostRollbackFailure;

            _presenter._lastState = RollbackChanges.EffectiveState;
            _presenter.RebuildTrackingFromCurrentPage();
            _presenter.VerifyPresentation(RollbackChanges.EffectiveState, _presenter.LifecycleOperationId());

            HashSet<Page> livePages = _presenter.CollectLivePages(_presenter.CurrentPage);
            var releaseCandidates = new HashSet<Page>(_createdPages, ReferenceEqualityComparer.Instance);
            releaseCandidates.UnionWith(_retiredPages);
            releaseCandidates.UnionWith(_dismissedModals.Keys);
            releaseCandidates.UnionWith(_poppedPages);
            foreach (Page page in releaseCandidates)
                if (_presenter._nativeTreeEpoch.IsOpen && !livePages.Contains(page))
                    await _presenter.ReleaseAndDiagnoseAsync(page);

            if (clearRootHost && _presenter._nativeTreeEpoch.IsOpen && _previousCurrentPage is not null)
            {
                await _presenter.ReleaseAndDiagnoseAsync(_previousCurrentPage);
                _presenter.InvokeRootPageChanged(null);
            }
        }

        public async ValueTask ReleaseCreatedPagesAsync()
        {
            foreach (Page page in _createdPages)
                await _presenter.ReleaseAndDiagnoseAsync(page);
        }

        public async ValueTask ReleaseAllNonLivePagesAsync()
        {
            HashSet<Page> livePages = _presenter.CollectLivePages(_presenter.CurrentPage);
            var candidates = new HashSet<Page>(_pageSnapshots.Keys, ReferenceEqualityComparer.Instance);
            candidates.UnionWith(_retiredPages);
            candidates.UnionWith(_createdPages);
            candidates.UnionWith(_dismissedModals.Keys);
            candidates.UnionWith(_poppedPages);
            foreach (Page page in candidates)
                if (_presenter._nativeTreeEpoch.IsOpen && !livePages.Contains(page))
                    await _presenter.ReleaseAndDiagnoseAsync(page);
        }

        public async ValueTask DisposeBranchHostUpdatesAsync()
        {
            if (_branchHostUpdatesFinalized)
                return;

            _branchHostUpdatesFinalized = true;
            Exception? disposalFailure = null;
            foreach (IMauiBranchHostUpdate update in _branchHostUpdates)
            {
                try
                {
                    await update.DisposeAsync();
                }
                catch (Exception ex)
                {
                    disposalFailure ??= ex;
                }
            }

            if (disposalFailure is not null)
                throw disposalFailure;
        }

        private void CapturePage(Page page, HashSet<Page> visited, string? ownerModalId)
        {
            if (!visited.Add(page))
                return;

            _pageSnapshots[page] = PageSnapshot.Capture(page);
            if (_presenter._branchHostPages.TryGetValue(page, out IMauiBranchHost? host))
            {
                foreach (MauiBranchHostBranch branch in host.Branches)
                    CapturePage(branch.Page, visited, ownerModalId);
                return;
            }

            switch (page)
            {
                case NavigationPage navigationPage:
                    Page[] stack = navigationPage.Navigation.NavigationStack.ToArray();
                    _navigationStacks[navigationPage] = new NavigationStackSnapshot(stack, ownerModalId);
                    foreach (Page child in stack)
                        CapturePage(child, visited, ownerModalId);
                    break;
            }
        }

        private sealed record NavigationStackSnapshot(Page[] Pages, string? OwnerModalId);

        private sealed record PageSnapshot(
            string? HostId,
            string? BranchId,
            string? RouteEntryId,
            string? ModalId,
            string? ModalRouteEntryId,
            string? PresentationOwnerRouteEntryId,
            string? PresentationPageKey,
            string? Title,
            ImageSource? IconImageSource,
            object? BindingContext)
        {
            public static PageSnapshot Capture(Page page) => new(
                GetHostId(page),
                GetBranchId(page),
                GetRouteEntryId(page),
                GetModalId(page),
                MauiPresentationMetadata.GetModalRouteEntryId(page),
                GetPresentationOwnerRouteEntryId(page),
                GetPresentationPageKey(page),
                page.Title,
                page.IconImageSource,
                page.BindingContext);

            public void Restore(Page page)
            {
                MauiPresentationMetadata.SetHostId(page, HostId);
                MauiPresentationMetadata.SetBranchId(page, BranchId);
                MauiPresentationMetadata.SetRouteEntryId(page, RouteEntryId);
                MauiPresentationMetadata.SetModalId(page, ModalId);
                MauiPresentationMetadata.SetModalRouteEntryId(page, ModalRouteEntryId);
                MauiPresentationMetadata.SetPresentationOwnerRouteEntryId(page, PresentationOwnerRouteEntryId);
                MauiPresentationMetadata.SetPresentationPageKey(page, PresentationPageKey);
                page.Title = Title;
                page.IconImageSource = IconImageSource;
                page.BindingContext = BindingContext;
            }
        }
    }

    private sealed record SuppressedNavigationPopFold(
        NavigationState EffectiveState,
        bool HadExternalPop,
        bool LogicalStateChanged,
        AppRoute? Route);

    private sealed record SuppressedModalDismissalFold(
        NavigationState EffectiveState,
        bool HadDismissal,
        bool LogicalStateChanged);

    private sealed record SuppressedNativeChangeFold(
        NavigationState EffectiveState,
        bool HadExternalChange,
        bool HostBackStateChanged,
        bool ModalDismissalStateChanged,
        AppRoute? Route);

    private sealed class ReleasedPageMarker
    {
    }

    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public static EmptyServiceProvider Instance { get; } = new();

        public object? GetService(Type serviceType) => null;
    }

}
