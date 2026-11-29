using AdamE.AppNav.Internal;
using AdamE.AppNav.State;

namespace AdamE.AppNav.Presentation;

/// <summary>
/// Describes a host-observed change from a committed router state to a new logical state.
/// </summary>
/// <param name="BaseState">
/// The committed router state the host observed before its change. The router applies the reconciliation only while
/// this exact instance is still its <c>CurrentState</c>.
/// </param>
/// <param name="TargetState">The logical state that matches the host after its change.</param>
/// <param name="Source">The host-neutral origin of the change.</param>
/// <param name="Route">
/// An optional fallback route to report in the result and history when the resolved window has no presented route.
/// </param>
/// <param name="Reason">An optional diagnostic reason.</param>
/// <remarks>
/// Reconciliations wait behind any in-flight navigation. If another operation commits first, the router rejects the
/// reconciliation with <see cref="Navigation.StaleNavigationReconciliationException"/> instead of overwriting the newer
/// state. <paramref name="BaseState"/> is compared by reference, so pass a state the router issued, such as the
/// <c>CurrentState</c> or plan target of a presentation context, rather than an equivalent rebuilt state.
/// </remarks>
public sealed record NavigationReconciliation(
    NavigationState BaseState,
    NavigationState TargetState,
    NavigationReconciliationSource Source,
    AppRoute? Route = null,
    string? Reason = null)
{
    /// <summary>
    /// Gets the affected window ID. When omitted, the router uses the sole added, removed, or replaced window
    /// in a multi-window reconciliation, or the target state's active window if it cannot identify a single change.
    /// If the resolved window is absent from the target state, the router uses the fallback route.
    /// </summary>
    public string? WindowId
    {
        get;
        init => field = NavigationIdentity.OptionalId(value, nameof(WindowId));
    }

    public NavigationState BaseState
    {
        get;
        init => field = NavigationIdentity.Required(value, nameof(BaseState));
    } = NavigationIdentity.Required(BaseState, nameof(BaseState));

    public NavigationState TargetState
    {
        get;
        init => field = NavigationIdentity.Required(value, nameof(TargetState));
    } = NavigationIdentity.Required(TargetState, nameof(TargetState));
}
