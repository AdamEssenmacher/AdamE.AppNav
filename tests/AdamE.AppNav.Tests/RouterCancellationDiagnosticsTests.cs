using System.Collections.Concurrent;
using System.Diagnostics;
using AdamE.AppNav.Back;
using AdamE.AppNav.Diagnostics;
using AdamE.AppNav.Navigation;
using AdamE.AppNav.Plans;
using AdamE.AppNav.Policies;
using AdamE.AppNav.Presentation;
using AdamE.AppNav.Requests;
using AdamE.AppNav.State;
using Microsoft.Extensions.Logging;

namespace AdamE.AppNav.Tests;

public sealed class RouterCancellationDiagnosticsTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData("Navigate", true)]
    [InlineData("Back", true)]
    [InlineData("Reconcile", true)]
    [InlineData("Refresh", true)]
    [InlineData("Navigate", false)]
    [InlineData("Back", false)]
    [InlineData("Reconcile", false)]
    [InlineData("Refresh", false)]
    public async Task RequestedCancellationDuringPresentationDoesNotReportFailure(string operation, bool shutdown)
    {
        var activities = new ConcurrentQueue<Activity>();
        // Initialize the shared source before ShouldListenTo can run during its construction.
        ActivitySource activitySource = NavigationActivitySources.Default;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source == activitySource,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activities.Enqueue
        };
        ActivitySource.AddActivityListener(listener);
        using var parentActivity = new Activity(nameof(RequestedCancellationDuringPresentationDoesNotReportFailure))
            .SetIdFormat(ActivityIdFormat.W3C)
            .Start();

        var cancellation = new CancellableStage();
        var events = new ConcurrentQueue<NavigationDiagnosticEvent>();
        var diagnostics = new NavigationDiagnostics();
        diagnostics.EventWritten += (_, diagnosticEvent) => events.Enqueue(diagnosticEvent);
        var presenter = new RecordingNavigationPresenter { OnApplyAsync = (_, _, token) => cancellation.WaitAsync(token) };
        var route = new TestRoutes.StoreRoute("northwind");
        NavigationState targetState = TestNavigationState.State(
            "main",
            TestNavigationState.Window(
                "main", TestNavigationState.Stack("stack", TestNavigationState.Entry("home", route))));
        await using var navigator = new RouterNavigator(
            TestRoutes.CreateTable(),
            TestNavigationPlanner.ForState(targetState),
            presenter,
            new RouterNavigatorOptions { InitialState = CreateStackWithBackTarget(), Diagnostics = diagnostics });
        NavigationState originalState = navigator.CurrentState;
        using var caller = new CancellationTokenSource();

        Task work = operation switch
        {
            "Navigate" => navigator.NavigateAsync(route, caller.Token).AsTask(),
            "Back" => navigator.BackAsync(cancellationToken: caller.Token).AsTask(),
            "Reconcile" => navigator.ReconcileAsync(
                new NavigationReconciliation(originalState, targetState, NavigationReconciliationSource.HostBack, route),
                caller.Token).AsTask(),
            "Refresh" => navigator.RefreshPresentationAsync(caller.Token).AsTask(),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };

        await cancellation.Started.Task.WaitAsync(TestTimeout);
        Task disposal = Task.CompletedTask;
        if (shutdown)
            disposal = navigator.DisposeAsync().AsTask();
        else
            caller.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work.WaitAsync(TestTimeout));
        await disposal.WaitAsync(TestTimeout);

        Assert.Same(originalState, navigator.CurrentState);
        Assert.Empty(navigator.History.Entries);
        Assert.Contains(events, e => e.Kind == NavigationDiagnosticEventKind.PresentationStarted);
        Assert.DoesNotContain(events, e => e.Kind is NavigationDiagnosticEventKind.PresentationCompleted
            or NavigationDiagnosticEventKind.BackCanceled || e.Severity == LogLevel.Error);
        Activity activity = Assert.Single(activities,
            activity => activity.ParentId == parentActivity.Id && activity.OperationName == $"Navigation.{operation}");
        Assert.Equal(ActivityStatusCode.Unset, activity.Status);
        Assert.Null(activity.GetTagItem("navigation.failure.type"));
    }

    [Theory]
    [InlineData(NavigationDiagnosticEventKind.RequestTransformStarted)]
    [InlineData(NavigationDiagnosticEventKind.RequestPolicyStarted)]
    [InlineData(NavigationDiagnosticEventKind.PlanningStarted)]
    [InlineData(NavigationDiagnosticEventKind.BackPolicyStarted)]
    public async Task CallerCancellationDuringAnAsyncStageDoesNotReportFailure(NavigationDiagnosticEventKind stage)
    {
        var cancellation = new CancellableStage();
        var events = new ConcurrentQueue<NavigationDiagnosticEvent>();
        var diagnostics = new NavigationDiagnostics();
        diagnostics.EventWritten += (_, diagnosticEvent) => events.Enqueue(diagnosticEvent);
        var presenter = new RecordingNavigationPresenter();
        IAppNavigationPlanner planner = stage == NavigationDiagnosticEventKind.PlanningStarted
            ? new TestNavigationPlanner(cancellation.PlanAsync)
            : TestNavigationPlanner.EchoStack();
        await using var navigator = new RouterNavigator(
            TestRoutes.CreateTable(),
            planner,
            presenter,
            new RouterNavigatorOptions
            {
                InitialState = CreateStackWithBackTarget(),
                Diagnostics = diagnostics,
                RequestTransformers = stage == NavigationDiagnosticEventKind.RequestTransformStarted ? [cancellation] : [],
                RequestPolicies = stage == NavigationDiagnosticEventKind.RequestPolicyStarted ? [cancellation] : [],
                BackNavigationPolicies = stage == NavigationDiagnosticEventKind.BackPolicyStarted ? [cancellation] : []
            });
        using var caller = new CancellationTokenSource();
        Task work = stage == NavigationDiagnosticEventKind.BackPolicyStarted
            ? navigator.BackAsync(cancellationToken: caller.Token).AsTask()
            : navigator.NavigateAsync(new TestRoutes.StoreRoute("northwind"), caller.Token).AsTask();

        await cancellation.Started.Task.WaitAsync(TestTimeout);
        caller.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work.WaitAsync(TestTimeout));
        Assert.Contains(events, e => e.Kind == stage);
        Assert.DoesNotContain(events, e => e.Severity == LogLevel.Error);
        Assert.Equal(0, presenter.ApplyCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PresentationFailuresStillReportErrors(bool cancelCaller)
    {
        using var caller = new CancellationTokenSource();
        Exception failure = cancelCaller
            ? new InvalidOperationException("Presentation failed during cancellation.")
            : new OperationCanceledException("The presenter canceled independently.");
        var presenter = new RecordingNavigationPresenter
        {
            OnApplyAsync = (_, _, _) =>
            {
                if (cancelCaller)
                    caller.Cancel();
                return ValueTask.FromException(failure);
            }
        };
        var events = new List<NavigationDiagnosticEvent>();
        var diagnostics = new NavigationDiagnostics();
        diagnostics.EventWritten += (_, diagnosticEvent) => events.Add(diagnosticEvent);
        await using var navigator = new RouterNavigator(
            TestRoutes.CreateTable(), TestNavigationPlanner.EchoStack(), presenter,
            new RouterNavigatorOptions { Diagnostics = diagnostics });

        Exception? thrown = await Record.ExceptionAsync(
            () => navigator.NavigateAsync(new TestRoutes.StoreRoute("northwind"), caller.Token).AsTask());

        Assert.Same(failure, thrown);
        Assert.Equal(
            [NavigationDiagnosticEventKind.PresentationFailed, NavigationDiagnosticEventKind.NavigationFailed],
            events.Where(e => e.Severity == LogLevel.Error).Select(e => e.Kind));
    }

    private static NavigationState CreateStackWithBackTarget() =>
        TestNavigationState.State("main",
            TestNavigationState.Window("main", TestNavigationState.Stack("stack",
                TestNavigationState.Entry("home", new TestRoutes.StoreRoute("northwind")),
                TestNavigationState.Entry("catalog", new TestRoutes.CatalogRoute("northwind")))));

    private sealed class CancellableStage : INavigationRequestTransformer, INavigationRequestPolicy, IBackNavigationPolicy
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask WaitAsync(CancellationToken cancellationToken)
        {
            Started.SetResult();
            return new ValueTask(Task.Delay(Timeout.Infinite, cancellationToken));
        }

        public async ValueTask<NavigationPlan> PlanAsync(
            NavigationPlanningContext context, CancellationToken cancellationToken)
        {
            await WaitAsync(cancellationToken);
            return new NavigationPlan(context.CurrentState);
        }

        public async ValueTask<RouterNavigationRequest> TransformAsync(
            NavigationRequestTransformContext context, CancellationToken cancellationToken)
        {
            await WaitAsync(cancellationToken);
            return context.Request;
        }

        public async ValueTask<RouterNavigationRequest> ApplyAsync(
            NavigationRequestPolicyContext context, CancellationToken cancellationToken)
        {
            await WaitAsync(cancellationToken);
            return context.Request;
        }

        public async ValueTask<BackNavigationPolicyDecision> EvaluateAsync(
            BackNavigationPolicyContext context, CancellationToken cancellationToken)
        {
            await WaitAsync(cancellationToken);
            return BackNavigationPolicyDecision.Continue;
        }
    }
}
