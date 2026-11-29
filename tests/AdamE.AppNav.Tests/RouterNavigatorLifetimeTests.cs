using System.Collections.Concurrent;
using AdamE.AppNav.Diagnostics;
using AdamE.AppNav.Navigation;
using AdamE.AppNav.Plans;
using AdamE.AppNav.Policies;
using AdamE.AppNav.Presentation;
using AdamE.AppNav.Requests;
using AdamE.AppNav.State;

namespace AdamE.AppNav.Tests;

public sealed class RouterNavigatorLifetimeTests
{
    [Fact]
    public async Task DisposeCancelsAcceptedNavigationBeforePresentationCommits()
    {
        var presenter = new BlockingFirstPresenter();
        var navigator = new RouterNavigator(
            TestRoutes.CreateTable(),
            TestNavigationPlanner.EchoStack(),
            presenter);
        Task<NavigationResult> navigation = navigator
            .NavigateAsync(new TestRoutes.StoreRoute("northwind"))
            .AsTask();
        await presenter.FirstApplyStarted;

        navigator.Dispose();
        presenter.ReleaseFirstApply();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => navigation);
        Assert.Same(NavigationState.Empty, navigator.CurrentState);
        Assert.Null(navigator.History.Current);
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            navigator.NavigateAsync(new TestRoutes.StoreRoute("contoso")).AsTask());
        await navigator.DisposeAsync();
    }

    [Fact]
    public async Task CancelledQueuedRefreshReleasesAdmissionWithoutReleasingTheHeldLock()
    {
        var timeout = TimeSpan.FromSeconds(5);
        var presenter = new BlockingFirstPresenter();
        var navigator = new RouterNavigator(
            TestRoutes.CreateTable(),
            TestNavigationPlanner.EchoStack(),
            presenter);
        Task<NavigationResult> navigation = navigator
            .NavigateAsync(new TestRoutes.StoreRoute("northwind"))
            .AsTask();
        using var cancellation = new CancellationTokenSource();
        Task<NavigationResult> nextNavigation;
        try
        {
            await presenter.FirstApplyStarted.WaitAsync(timeout);
            Task refresh = navigator.RefreshPresentationAsync(cancellation.Token).AsTask();
            Assert.False(refresh.IsCompleted);

            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refresh.WaitAsync(timeout));

            nextNavigation = navigator.NavigateAsync(new TestRoutes.StoreRoute("contoso")).AsTask();
            Assert.False(nextNavigation.IsCompleted);
            Assert.Equal(1, presenter.ApplyCount);
        }
        finally
        {
            presenter.ReleaseFirstApply();
        }

        await navigation.WaitAsync(timeout);
        Assert.True((await nextNavigation.WaitAsync(timeout)).Presented);
        await navigator.DisposeAsync().AsTask().WaitAsync(timeout);
        Assert.Equal(2, presenter.ApplyCount);
    }

    [Fact]
    public async Task WorkThatReturnsAfterPresentationCommitStillCompletesDuringShutdown()
    {
        var presenter = new BlockingFirstPresenter(throwWhenCancellationObserved: false);
        var navigator = new RouterNavigator(
            TestRoutes.CreateTable(),
            TestNavigationPlanner.EchoStack(),
            presenter);
        Task<NavigationResult> navigation = navigator
            .NavigateAsync(new TestRoutes.StoreRoute("northwind"))
            .AsTask();
        await presenter.FirstApplyStarted;

        navigator.Dispose();
        presenter.ReleaseFirstApply();

        NavigationResult result = await navigation;
        Assert.True(result.Presented);
        Assert.Same(result.State, navigator.CurrentState);
        Assert.NotNull(navigator.History.Current);
        await navigator.DisposeAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposeAsyncCancelsPresenterReconciliationWithoutFailureDiagnostics(bool reconciliationIsApplying)
    {
        var timeout = TimeSpan.FromSeconds(5);
        var presenter = new BlockingFirstPresenter();
        var diagnostics = new NavigationDiagnostics();
        var events = new ConcurrentQueue<NavigationDiagnosticEvent>();
        diagnostics.EventWritten += (_, diagnosticEvent) => events.Enqueue(diagnosticEvent);
        var navigator = new RouterNavigator(
            TestRoutes.CreateTable(),
            TestNavigationPlanner.EchoStack(),
            presenter,
            new RouterNavigatorOptions { Diagnostics = diagnostics });

        Task<NavigationResult>? navigation = null;
        if (!reconciliationIsApplying)
        {
            navigation = navigator.NavigateAsync(new TestRoutes.StoreRoute("northwind")).AsTask();
            await presenter.FirstApplyStarted.WaitAsync(timeout);
        }

        NavigationState reconciledState = TestNavigationState.State(
            "main",
            TestNavigationState.Window(
                "main",
                TestNavigationState.Stack(
                    "stack",
                    TestNavigationState.Entry("catalog", new TestRoutes.CatalogRoute("northwind")))));
        presenter.RequestReconciliation(new NavigationReconciliation(
            navigator.CurrentState,
            reconciledState,
            NavigationReconciliationSource.HostBack,
            new TestRoutes.CatalogRoute("northwind")));
        Task reconciliation = navigator.WhenReconciliationIdleAsync();
        if (reconciliationIsApplying)
            await presenter.FirstApplyStarted.WaitAsync(timeout);

        Task shutdown = navigator.DisposeAsync().AsTask();
        try
        {
            Assert.False(shutdown.IsCompleted);
            Assert.Equal(0, presenter.HandlerCount);

            // With navigation still holding the gate, shutdown must withdraw the waiting reconciliation.
            if (!reconciliationIsApplying)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reconciliation.WaitAsync(timeout));
        }
        finally
        {
            presenter.ReleaseFirstApply();
        }

        if (reconciliationIsApplying)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reconciliation.WaitAsync(timeout));
        if (navigation is not null)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => navigation.WaitAsync(timeout));
        await shutdown.WaitAsync(timeout);

        Assert.Equal(1, presenter.ApplyCount);
        Assert.Same(NavigationState.Empty, navigator.CurrentState);
        Assert.Null(navigator.History.Current);
        Assert.DoesNotContain(events, e => e.Kind == NavigationDiagnosticEventKind.ReconciliationFailed);
        Assert.DoesNotContain(events, e => e.Kind == NavigationDiagnosticEventKind.PresentationFailed &&
            Equals(e.Data[NavigationDiagnosticDataKeys.PlanKind], NavigationPlanKind.Reconcile.ToString()));
    }

    [Fact]
    public void FactoryNavigatorExposesAndHonorsSynchronousOwnership()
    {
        var presenter = new BlockingFirstPresenter();
        var planner = new DisposablePlanner();
        IRouterNavigator navigator = RouterNavigatorFactory.Create(
            TestRoutes.CreateTable(),
            planner,
            presenter);

        Assert.Equal(1, presenter.HandlerCount);

        navigator.Dispose();

        Assert.Equal(0, presenter.HandlerCount);
        Assert.False(presenter.Disposed);
        Assert.False(planner.Disposed);
    }

    [Fact]
    public async Task DisposeDoesNotWaitForCancellationCallbacksButDisposeAsyncDoes()
    {
        var planner = new BlockingCancellationPlanner();
        var navigator = new RouterNavigator(
            TestRoutes.CreateTable(),
            planner,
            NullNavigationPresenter.Instance);
        Task<NavigationResult> navigation = navigator
            .NavigateAsync(new TestRoutes.StoreRoute("northwind"))
            .AsTask();
        await planner.Started;

        Task dispose = Task.Run(navigator.Dispose);
        Task shutdown = Task.CompletedTask;
        try
        {
            await dispose.WaitAsync(TimeSpan.FromSeconds(5));
            await planner.CancellationCallbackStarted.WaitAsync(TimeSpan.FromSeconds(5));
            shutdown = navigator.DisposeAsync().AsTask();
            Assert.False(shutdown.IsCompleted);
        }
        finally
        {
            planner.ReleaseCancellationCallback();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => navigation);
        await shutdown;
    }

    private sealed class BlockingFirstPresenter(bool throwWhenCancellationObserved = true) : INavigationPresenter, IDisposable
    {
        private readonly TaskCompletionSource<bool> _firstApplyStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _releaseFirstApply =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private EventHandler<NavigationReconciliationRequestedEventArgs>? _reconciliationRequested;

        public event EventHandler<NavigationReconciliationRequestedEventArgs>? ReconciliationRequested
        {
            add => _reconciliationRequested += value;
            remove => _reconciliationRequested -= value;
        }

        public Task FirstApplyStarted => _firstApplyStarted.Task;

        public int ApplyCount { get; private set; }

        public int HandlerCount => _reconciliationRequested?.GetInvocationList().Length ?? 0;

        public bool Disposed { get; private set; }

        public async ValueTask ApplyAsync(
            NavigationPlan plan,
            NavigationPresentationContext context,
            CancellationToken cancellationToken = default)
        {
            ApplyCount++;
            if (ApplyCount != 1)
                return;

            _firstApplyStarted.TrySetResult(true);
            await _releaseFirstApply.Task;
            if (throwWhenCancellationObserved)
                cancellationToken.ThrowIfCancellationRequested();
        }

        public void RequestReconciliation(NavigationReconciliation reconciliation)
        {
            _reconciliationRequested?.Invoke(
                this,
                new NavigationReconciliationRequestedEventArgs(reconciliation));
        }

        public void ReleaseFirstApply()
        {
            _releaseFirstApply.TrySetResult(true);
        }

        public void Dispose()
        {
            Disposed = true;
        }
    }

    private sealed class DisposablePlanner : IAppNavigationPlanner, IDisposable
    {
        public bool Disposed { get; private set; }

        public ValueTask<NavigationPlan> CreatePlanAsync(
            NavigationPlanningContext context,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public void Dispose()
        {
            Disposed = true;
        }
    }

    private sealed class BlockingCancellationPlanner : IAppNavigationPlanner
    {
        private readonly TaskCompletionSource<bool> _started =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _cancellationCallbackStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _releaseCancellationCallback =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationTokenRegistration _registration;

        public Task Started => _started.Task;

        public Task CancellationCallbackStarted => _cancellationCallbackStarted.Task;

        public async ValueTask<NavigationPlan> CreatePlanAsync(
            NavigationPlanningContext context,
            CancellationToken cancellationToken = default)
        {
            _registration = cancellationToken.Register(() =>
            {
                _cancellationCallbackStarted.TrySetResult(true);
                _releaseCancellationCallback.Task.GetAwaiter().GetResult();
            });
            _started.TrySetResult(true);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("The cancellation wait completed unexpectedly.");
        }

        public void ReleaseCancellationCallback()
        {
            _releaseCancellationCallback.TrySetResult(true);
            _registration.Dispose();
        }
    }
}
