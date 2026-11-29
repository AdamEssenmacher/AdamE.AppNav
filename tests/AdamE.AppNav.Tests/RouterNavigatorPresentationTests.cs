using System.Threading.Channels;
using AdamE.AppNav.Diagnostics;
using AdamE.AppNav.Navigation;
using AdamE.AppNav.Plans;
using AdamE.AppNav.Presentation;
using AdamE.AppNav.Requests;
using AdamE.AppNav.State;

namespace AdamE.AppNav.Tests;

public sealed class RouterNavigatorPresentationTests
{
    [Fact]
    public async Task SettlementDoesNotBlockNavigationAndReportsFailureWithoutChangingOutcome()
    {
        var diagnostics = new NavigationDiagnostics();
        var failures = Channel.CreateUnbounded<NavigationDiagnosticEvent>();
        diagnostics.EventWritten += (_, diagnosticEvent) =>
        {
            if (diagnosticEvent.Kind == NavigationDiagnosticEventKind.PresentationSettlementFailed)
                failures.Writer.TryWrite(diagnosticEvent);
        };

        var presenter = new SettlingPresenter();
        await using var navigator = new RouterNavigator(TestRoutes.CreateTable(), TestNavigationPlanner.EchoStack(),
            presenter, new RouterNavigatorOptions { Diagnostics = diagnostics });
        var entered = new TaskCompletionSource<(NavigationState State, string OperationId, int HistoryCount)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        presenter.Settle = (state, operationId) =>
        {
            if (!entered.TrySetResult((state, operationId, navigator.History.Entries.Count)))
                return ValueTask.CompletedTask;

            // Also block the synchronous part of cleanup to catch accidental inline invocation.
            finish.Task.GetAwaiter().GetResult();
            throw new InvalidOperationException("Post-commit cleanup failed.");
        };

        var timeout = TimeSpan.FromSeconds(5);
        try
        {
            var result = await navigator.NavigateAsync(RouterNavigationRequest.FromRoute(
                new TestRoutes.StoreRoute("northwind"), NavigationRequestSource.Test)).AsTask().WaitAsync(timeout);
            var first = await entered.Task.WaitAsync(timeout);
            await navigator.RefreshPresentationAsync().AsTask().WaitAsync(timeout);

            Assert.True(result.Presented);
            Assert.Same(result.State, first.State);
            Assert.Same(result.State, navigator.CurrentState);
            Assert.Equal(1, first.HistoryCount);
            Assert.Single(navigator.History.Entries);
            Assert.Equal(presenter.AppliedOperations[0], first.OperationId);
        }
        finally
        {
            finish.TrySetResult();
        }

        var failure = await failures.Reader.ReadAsync().AsTask().WaitAsync(timeout);
        Assert.Equal((await entered.Task).OperationId, failure.OperationId);
        Assert.Equal(NavigationDiagnosticPhase.Presentation, failure.Phase);
    }

    [Fact]
    public async Task FailedPresentationSettlementReportsItsOwnFaultAndPreservesApplyFailure()
    {
        var diagnostics = new NavigationDiagnostics();
        var settlementFailure = new TaskCompletionSource<NavigationDiagnosticEvent>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        diagnostics.EventWritten += (_, diagnosticEvent) =>
        {
            if (diagnosticEvent.Kind == NavigationDiagnosticEventKind.PresentationSettlementFailed)
                settlementFailure.TrySetResult(diagnosticEvent);
        };
        var applyFailure = new InvalidOperationException("Apply failed after rollback.");
        var presenter = new SettlingPresenter { ApplyFailure = applyFailure };
        await using var navigator = new RouterNavigator(TestRoutes.CreateTable(), TestNavigationPlanner.EchoStack(),
            presenter, new RouterNavigatorOptions { Diagnostics = diagnostics });
        var original = navigator.CurrentState;
        var settled = new TaskCompletionSource<NavigationState>(TaskCreationOptions.RunContinuationsAsynchronously);
        presenter.Settle = (state, _) =>
        {
            settled.SetResult(state);
            throw new ApplicationException("Restored surface cleanup failed.");
        };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => navigator.NavigateAsync(
            RouterNavigationRequest.FromRoute(new TestRoutes.StoreRoute("northwind"), NavigationRequestSource.Test)).AsTask());
        var diagnostic = await settlementFailure.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Same(applyFailure, error);
        Assert.Same(original, await settled.Task);
        Assert.Same(original, navigator.CurrentState);
        Assert.Empty(navigator.History.Entries);
        Assert.Equal(Assert.Single(presenter.AppliedOperations), diagnostic.OperationId);
    }

    [Fact]
    public async Task DisposalWaitsForSettlementStartedByAnOperationInFlightAndIgnoresItsFailure()
    {
        var presenter = new SettlingPresenter
        {
            ApplyGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var navigator = new RouterNavigator(TestRoutes.CreateTable(), TestNavigationPlanner.EchoStack(), presenter);
        var settling = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        presenter.Settle = async (_, operationId) =>
        {
            settling.TrySetResult(operationId);
            await finish.Task.ConfigureAwait(false);
            throw new InvalidOperationException("Cleanup failed during shutdown.");
        };

        var timeout = TimeSpan.FromSeconds(5);
        try
        {
            // Dispose while the operation still holds admission, so its settlement is registered during shutdown.
            Task navigation = navigator.NavigateAsync(RouterNavigationRequest.FromRoute(
                new TestRoutes.StoreRoute("northwind"), NavigationRequestSource.Test)).AsTask();
            await presenter.Applying.Task.WaitAsync(timeout);
            Task shutdown = navigator.DisposeAsync().AsTask();
            presenter.ApplyGate.SetResult();
            await Task.WhenAny(navigation).WaitAsync(timeout);

            Assert.Equal(Assert.Single(presenter.AppliedOperations), await settling.Task.WaitAsync(timeout));
            await Task.Delay(100);
            Assert.False(shutdown.IsCompleted, "Disposal completed while presentation settlement was still running.");

            finish.SetResult();
            await shutdown.WaitAsync(timeout);
        }
        finally
        {
            finish.TrySetResult();
            presenter.ApplyGate.TrySetResult();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SettlementCannotStartOrJoinRouterDisposal(bool shutdownStarted)
    {
        var presenter = new SettlingPresenter();
        var navigator = new RouterNavigator(TestRoutes.CreateTable(), TestNavigationPlanner.EchoStack(), presenter);
        var otherNavigator = new RouterNavigator(
            TestRoutes.CreateTable(), TestNavigationPlanner.EchoStack(), new SettlingPresenter());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkDisposal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkedDisposal = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkAfterSettlement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? disposeFromCapturedContext = null;
        var timeout = TimeSpan.FromSeconds(5);

        presenter.Settle = async (_, _) =>
        {
            disposeFromCapturedContext = Task.Run(async () =>
            {
                await checkAfterSettlement.Task.WaitAsync(timeout);
                await navigator.DisposeAsync();
            });
            entered.SetResult();
            await checkDisposal.Task.WaitAsync(timeout);
            await otherNavigator.DisposeAsync().AsTask().WaitAsync(timeout);
            checkedDisposal.SetResult(Record.Exception(() => { _ = navigator.DisposeAsync(); }));
        };

        try
        {
            await navigator.NavigateAsync(new TestRoutes.StoreRoute("first")).AsTask().WaitAsync(timeout);
            await entered.Task.WaitAsync(timeout);
            Task? shutdown = shutdownStarted ? navigator.DisposeAsync().AsTask() : null;
            checkDisposal.SetResult();

            var exception = Assert.IsType<InvalidOperationException>(await checkedDisposal.Task.WaitAsync(timeout));
            Assert.Contains("DisposeAsync", exception.Message, StringComparison.Ordinal);
            if (!shutdownStarted)
            {
                presenter.Settle = null;
                Assert.True((await navigator.NavigateAsync(new TestRoutes.StoreRoute("later"))
                    .AsTask().WaitAsync(timeout)).Presented);
            }

            await (shutdown ?? navigator.DisposeAsync().AsTask()).WaitAsync(timeout);
        }
        finally
        {
            checkDisposal.TrySetResult();
            checkAfterSettlement.TrySetResult();
            if (disposeFromCapturedContext is { } disposal)
                await disposal.WaitAsync(timeout);
        }
    }

    private sealed class SettlingPresenter : INavigationPresenter, INavigationPresentationSettlement
    {
        public List<string> AppliedOperations { get; } = [];
        public Exception? ApplyFailure { get; init; }
        public TaskCompletionSource? ApplyGate { get; init; }
        public TaskCompletionSource Applying { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Func<NavigationState, string, ValueTask>? Settle { get; set; }

        public event EventHandler<NavigationReconciliationRequestedEventArgs>? ReconciliationRequested
        {
            add { }
            remove { }
        }

        public async ValueTask ApplyAsync(NavigationPlan plan, NavigationPresentationContext context,
            CancellationToken cancellationToken = default)
        {
            AppliedOperations.Add(context.OperationId);
            Applying.TrySetResult();
            if (ApplyGate is { } gate)
                await gate.Task.ConfigureAwait(false);
            if (ApplyFailure is { } failure)
                throw failure;
        }

        public ValueTask OnPresentationSettledAsync(NavigationState state, string operationId) =>
            Settle?.Invoke(state, operationId) ?? ValueTask.CompletedTask;
    }

    [Fact]
    public async Task NavigationFinalizesPresentedRouteForPresenterResultAndHistory()
    {
        var requestedRoute = new TestRoutes.StoreRoute("requested");
        var rewrittenRoute = new TestRoutes.CatalogRoute("northwind");
        var rewrittenState = TestNavigationState.State(
            "main",
            TestNavigationState.Window(
                "main",
                TestNavigationState.Stack(
                    "stack",
                    TestNavigationState.Entry("rewritten", rewrittenRoute))));
        var presenter = new RecordingNavigationPresenter();
        var planner = TestNavigationPlanner.ForState(rewrittenState);
        var navigator = new RouterNavigator(
            TestRoutes.CreateTable(),
            planner,
            presenter);

        var result = await navigator.NavigateAsync(RouterNavigationRequest.FromRoute(
            requestedRoute, NavigationRequestSource.Test));

        Assert.Equal(requestedRoute, planner.LastRoute);
        Assert.Equal(rewrittenState, presenter.LastPlan?.TargetState);
        Assert.Equal(rewrittenRoute, presenter.LastContext!.Route);
        Assert.Equal(rewrittenRoute, result.Route);
        Assert.Equal(rewrittenRoute, navigator.History.Current!.Route);
    }

    [Fact]
    public async Task PresenterRequestedReconciliationCommitsStateAndHistory()
    {
        var presenter = new RecordingNavigationPresenter();
        var navigator = new RouterNavigator(
            TestRoutes.CreateTable(),
            TestNavigationPlanner.EchoStack(),
            presenter);
        var reconciledRoute = new TestRoutes.CatalogRoute("northwind");
        var reconciledState = TestNavigationState.State(
            "main",
            TestNavigationState.Window(
                "main",
                TestNavigationState.Stack(
                    "stack",
                    TestNavigationState.Entry("catalog", reconciledRoute))));

        presenter.RequestReconciliation(new NavigationReconciliation(
            navigator.CurrentState,
            reconciledState,
            NavigationReconciliationSource.HostBack,
            reconciledRoute,
            "test reconciliation"));
        await navigator.WhenReconciliationIdleAsync();

        Assert.Equal(reconciledState, navigator.CurrentState);
        Assert.Equal(NavigationRequestSource.HostReconciliation, navigator.History.Current!.Request.Source);
        Assert.Equal(reconciledRoute, navigator.History.Current.Route);
        Assert.Equal(1, presenter.ApplyCount);
        Assert.Equal(NavigationPlanKind.Reconcile, presenter.LastPlan?.Kind);
    }

    [Fact]
    public async Task ReconciliationFinalizesPresentedRouteBeforeCommittingState()
    {
        var rewrittenRoute = new TestRoutes.CatalogRoute("northwind");
        var rewrittenState = TestNavigationState.State(
            "main",
            TestNavigationState.Window(
                "main",
                TestNavigationState.Stack(
                    "stack",
                    TestNavigationState.Entry("rewritten", rewrittenRoute))));
        var presenter = new RecordingNavigationPresenter();
        var navigator = new RouterNavigator(
            TestRoutes.CreateTable(),
            TestNavigationPlanner.EchoStack(),
            presenter);
        var requestedRoute = new TestRoutes.StoreRoute("requested");

        var result = await navigator.ReconcileAsync(new NavigationReconciliation(
            navigator.CurrentState,
            rewrittenState,
            NavigationReconciliationSource.HostBack,
            requestedRoute,
            "test reconciliation"));

        Assert.Equal(1, presenter.ApplyCount);
        Assert.Equal(NavigationPlanKind.Reconcile, presenter.LastPlan?.Kind);
        Assert.Equal(rewrittenState, presenter.LastPlan?.TargetState);
        Assert.Equal(rewrittenRoute, presenter.LastContext!.Route);
        Assert.Equal(rewrittenRoute, result.Route);
        Assert.Equal(rewrittenState, result.State);
        Assert.False(result.Presented);
        Assert.Equal(rewrittenState, navigator.CurrentState);
        Assert.Equal(rewrittenRoute, navigator.History.Current!.Route);
        Assert.Equal(rewrittenState, navigator.History.Current.State);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ReconciliationPresenterFailureDoesNotCommitStateOrHistory(
        bool presenterRequested, bool throwsCancellationWithoutShutdown)
    {
        var initialState = TestNavigationState.State(
            "main",
            TestNavigationState.Window(
                "main",
                TestNavigationState.Stack(
                    "stack",
                    TestNavigationState.Entry("home", new TestRoutes.StoreRoute("northwind")))));
        Exception failure = throwsCancellationWithoutShutdown
            ? new OperationCanceledException("Presenter canceled without navigator shutdown.")
            : new InvalidOperationException("Presentation failed.");
        var presenter = new RecordingNavigationPresenter { ThrowOnApply = failure };
        var diagnostics = new NavigationDiagnostics();
        var events = new List<NavigationDiagnosticEvent>();
        diagnostics.EventWritten += (_, diagnosticEvent) => events.Add(diagnosticEvent);
        var navigator = new RouterNavigator(
            TestRoutes.CreateTable(),
            TestNavigationPlanner.EchoStack(),
            presenter,
            new RouterNavigatorOptions
            {
                InitialState = initialState,
                Diagnostics = diagnostics
            });
        var reconciledState = TestNavigationState.State(
            "main",
            TestNavigationState.Window(
                "main",
                TestNavigationState.Stack(
                    "stack",
                    TestNavigationState.Entry("catalog", new TestRoutes.CatalogRoute("northwind")))));

        var reconciliation = new NavigationReconciliation(
            navigator.CurrentState,
            reconciledState,
            NavigationReconciliationSource.HostBack,
            new TestRoutes.CatalogRoute("northwind"),
            "test reconciliation");
        Task operation;
        if (presenterRequested)
        {
            presenter.RequestReconciliation(reconciliation);
            operation = navigator.WhenReconciliationIdleAsync();
        }
        else
        {
            operation = navigator.ReconcileAsync(reconciliation).AsTask();
        }

        Exception? thrown = await Record.ExceptionAsync(() => operation.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Same(failure, thrown);

        Assert.Equal(1, presenter.ApplyCount);
        Assert.Equal(initialState, navigator.CurrentState);
        Assert.Empty(navigator.History.Entries);
        NavigationDiagnosticEvent presentationFailure =
            Assert.Single(events, e => e.Kind == NavigationDiagnosticEventKind.PresentationFailed);
        NavigationDiagnosticEvent reconciliationFailure =
            Assert.Single(events, e => e.Kind == NavigationDiagnosticEventKind.ReconciliationFailed);
        Assert.Equal(presentationFailure.OperationId, reconciliationFailure.OperationId);
        Assert.DoesNotContain(events, e => e.Kind == NavigationDiagnosticEventKind.PresentationCompleted);
        Assert.DoesNotContain(events, e => e.Kind == NavigationDiagnosticEventKind.ReconciliationCompleted);
    }
}
