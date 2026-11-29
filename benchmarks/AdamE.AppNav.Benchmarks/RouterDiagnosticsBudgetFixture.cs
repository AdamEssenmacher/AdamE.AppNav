using AdamE.AppNav.Back;
using AdamE.AppNav.Navigation;
using AdamE.AppNav.Plans;
using AdamE.AppNav.Presentation;
using AdamE.AppNav.Routing;
using AdamE.AppNav.State;
using Microsoft.Extensions.Logging;

namespace AdamE.AppNav.Benchmarks;

internal sealed class RouterDiagnosticsBudgetFixture : IDisposable
{
    private static readonly RouteEntry Home = new("home", new ExplicitTargetRoute(1));
    private static readonly RouteEntry Detail = new("detail", new ExplicitTargetRoute(2));
    private static readonly NavigationState HomeState =
        new([new WindowNode("main", new StackNode("root", [Home]))], "main");
    private static readonly NavigationState DetailState =
        new([new WindowNode("main", new StackNode("root", [Home, Detail]))], "main");
    private static readonly NavigationReconciliation ToHome =
        new(DetailState, HomeState, NavigationReconciliationSource.HostBack, Home.Route);
    private static readonly NavigationReconciliation ToDetail =
        new(HomeState, DetailState, NavigationReconciliationSource.HostBack, Detail.Route);

    private readonly IRouterNavigator _router;

    public RouterDiagnosticsBudgetFixture(ILogger? logger)
    {
        _router = RouterNavigatorFactory.Create(
            RouteTable.Create(static _ => { }),
            BenchmarkNavigationPlanner.Instance,
            BenchmarkNavigationPresenter.Instance,
            new RouterNavigatorFactoryOptions
            {
                InitialState = HomeState,
                BackNavigationPolicies = [new AllowBackPolicy()],
                MaxHistoryEntries = 1,
                Logger = logger
            });
    }

    public void PrepareBack()
    {
        // Restore the popped entry outside the measured operation.
        Apply(new NavigationReconciliation(
            _router.CurrentState, DetailState, NavigationReconciliationSource.HostBack, Detail.Route));
    }

    public NavigationResult Back()
    {
        BackNavigationResult result = _router.BackAsync().GetAwaiter().GetResult();
        if (result.Status != BackNavigationStatus.Completed || result.NavigationResult?.Plan.Kind != NavigationPlanKind.Back)
            throw new InvalidOperationException("The Back allocation scenario did not complete a Back plan.");
        return result.NavigationResult;
    }

    public void PrepareReconciliation()
    {
        // Back builds a new state instance. Start the alternating requests from their exact base state.
        Apply(new NavigationReconciliation(
            _router.CurrentState, HomeState, NavigationReconciliationSource.HostBack, Home.Route));
    }

    public NavigationResult Reconcile() => Apply(ReferenceEquals(_router.CurrentState, HomeState) ? ToDetail : ToHome);

    public object? Refresh()
    {
        _router.RefreshPresentationAsync().GetAwaiter().GetResult();
        return null;
    }

    public void Dispose() => _router.Dispose();

    private NavigationResult Apply(NavigationReconciliation reconciliation)
    {
        // The value task can wrap an incomplete task, so wait through the Task API.
        NavigationResult result = _router.ReconcileAsync(reconciliation).AsTask().GetAwaiter().GetResult();
        return result.Plan.Kind == NavigationPlanKind.Reconcile && ReferenceEquals(result.State, reconciliation.TargetState)
            ? result
            : throw new InvalidOperationException("The reconciliation allocation scenario did not commit the target state.");
    }

    private sealed class AllowBackPolicy : IBackNavigationPolicy
    {
        public ValueTask<BackNavigationPolicyDecision> EvaluateAsync(
            BackNavigationPolicyContext context,
            CancellationToken cancellationToken = default) => ValueTask.FromResult(BackNavigationPolicyDecision.Continue);
    }
}
