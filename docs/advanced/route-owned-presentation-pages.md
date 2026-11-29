# Route-owned presentation pages

[Documentation home](../index.md)

This is an advanced MAUI feature. A setup wizard, checkout flow, or editor can
remain one semantic `AppRoute` while several native pages participate in iOS
swipe-back and Android system Back.

This is the clearest MAUI example of why a route is not a page. The route owns
one logical destination and one logical history entry; its native presentation
can still span several pages. Those pages are implementation details of the
destination rather than additional semantic routes.

## Push and pop presentation pages

Register each presentation page with DI, then inject
`IMauiRoutePresentationNavigator` into the route page or its presentation
model:

```csharp
services.AddTransient<ShippingPage>();
services.AddTransient<ReviewPage>();

await presentationNavigator.PushAsync<ShippingPage>("shipping");
await presentationNavigator.PushAsync<ReviewPage>("review");
```

Each logical route entry owns a native segment: its route page followed by its
presentation pages. AppNav preserves the segment while the owner remains in the
logical stack and releases the whole segment when the owner is removed.

Presentation pages:

- do not add routes, route entries, or logical history;
- inherit the owner page binding context by default;
- are resolved in independent DI scopes and released when popped, and keep
  their owner's route-entry lease, and so its scope, alive until then;
- require a nonblank key unique within the owner segment;
- are transient and are not restored after process recreation.

The active route must be hosted by a router-owned `NavigationPage`. A route-only
modal without a navigation stack cannot push presentation pages.

## Lifecycle hooks

The MAUI page factory opens an [entry lease](entry-leases.md) for each
route-entry occurrence it presents and gives that lease one DI scope.
A page rebuilt for an entry that is still committed resolves from the same
scope, and the scope is disposed only after the commit that drops the entry and
the release of every page built for it. When the application opened the entry's
lease itself, it owns what the entry borrows, and each page keeps a scope of
its own.

Route pages can receive constructor-injected, scoped
`IMauiRoutePageLifecycleHook` services. AppNav enters `OnPageCreatedAsync`,
`OnPageUpdatedAsync`, and `OnPageReleasedAsync` on the MAUI main thread and
restores main-thread affinity before invoking the next callback or touching the
page afterward. A hook remains responsible for its own continuation choices.
A rollback may issue a compensating update with the previous route entry, so
update hooks must support that call.

A hook cannot synchronously or asynchronously re-enter `NavigateAsync`,
`BackAsync`, or `ReconcileAsync` on the same `IRouterNavigator`. Begin any
follow-up navigation after the hook and its owning router operation complete.
Reentrant calls fail immediately with `InvalidOperationException`.

## Window recreation

When MAUI destroys the attached window, AppNav drops its native pages. It keeps
the committed routes, logical modals, and live route-entry scopes. Navigation
during the gap updates the logical state. An in-flight navigation also commits
logically when window destruction interrupts native presentation. Caller
cancellation, shutdown, and presentation failures other than cancellation still
prevent commit before the logical commit point. Starting the replacement
window rebuilds fresh pages and restores logical modals after attaching the new root.
Route-owned presentation pages are transient and must be opened again.

Destruction skips page-release hooks on abandoned pages. Keep resources that
must be disposed independently of a page in its DI scope or route-entry lease.

## Transaction and Back behavior

AppNav stages replacements, retains removed pages until commit, suppresses
transient reconciliation, verifies the target, then releases retired pages.
Failure or cancellation before commit restores the prior native and logical
state. A failed rollback triggers verified full recovery; failure of both paths
faults the presenter with `MauiPresentationConsistencyException`.

Native Back pops the top presentation page without removing the logical route.
Call `IMauiRoutePresentationNavigator.PopAsync()` for an explicit
presentation-only Back command. `IRouterNavigator.BackAsync()` remains logical
and may remove the owning route.

## Next steps

- Return to [MAUI integration](../guides/02-maui-integration.md).
- Diagnose failures with [Troubleshooting](../guides/07-troubleshooting.md).
- Read the [adapter contract](adapter-contract.md) for transaction ownership.
