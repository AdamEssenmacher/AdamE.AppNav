using AdamE.AppNav.History;
using AdamE.AppNav.Leases;
using AdamE.AppNav.Maui;
using AdamE.AppNav.Maui.DependencyInjection;
using AdamE.AppNav.Navigation;
using AdamE.AppNav.Plans;
using AdamE.AppNav.Planning;
using AdamE.AppNav.Presentation;
using AdamE.AppNav.Requests;
using AdamE.AppNav.Routing;
using AdamE.AppNav.State;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Controls;

namespace AdamE.AppNav.Maui.Tests;

#if ANDROID || IOS || MACCATALYST
[CollectionDefinition(CollectionName, DisableParallelization = true)]
public sealed class MauiPlatformWindowIntegrationCollection
{
    public const string CollectionName = "MAUI platform window integration";
}

[Collection(MauiPlatformWindowIntegrationCollection.CollectionName)]
public sealed class MauiPlatformWindowIntegrationTests
{
    [Fact]
    public Task HostlessNavigationPreservesTheHomeScopeAndOpensTheNewDetailLease() =>
        MainThread.InvokeOnMainThreadAsync(async () =>
        {
            var first = new Window(new ContentPage());
            await using var provider = CreateServices();
            var startup = provider.GetRequiredService<IAppNavStartupService>();
            var navigator = provider.GetRequiredService<IRouterNavigator>();
            Assert.Equal(AppNavStartupOutcome.FallbackNavigated, (await startup.StartAsync(first)).Outcome);
            var oldRoot = Assert.IsType<NavigationPage>(first.Page);
            var home = Assert.IsType<PlatformHomePage>(oldRoot.CurrentPage);

            ((Microsoft.Maui.IWindow)first).Created();
            ((Microsoft.Maui.IWindow)first).Destroying();
            await navigator.NavigateAsync(new PlatformDetailRoute("hostless"));
            var replacement = new Window(new ContentPage());
            var result = await startup.StartAsync(replacement);
            Assert.True(result.Succeeded, result.Exception?.ToString());
            Assert.Equal(AppNavStartupOutcome.NoNavigation, result.Outcome);

            var root = Assert.IsType<NavigationPage>(replacement.Page);
            var rebuiltHome = Assert.IsType<PlatformHomePage>(root.Navigation.NavigationStack[0]);
            Assert.NotSame(home, rebuiltHome);
            Assert.Same(home.Scope, rebuiltHome.Scope);
            Assert.Equal(0, home.Scope.DisposeCount);
            Assert.IsType<PlatformDetailPage>(root.CurrentPage);
            AssertLogicalStack(navigator, typeof(PlatformHomeRoute), typeof(PlatformDetailRoute));
            await provider.DisposeAsync();
            Assert.Equal(1, home.Scope.DisposeCount);
        });

    [Fact]
    public Task RealWindowNavigationAndBackKeepLogicalNativeHistoryAndScopesConsistent()
    {
        return MainThread.InvokeOnMainThreadAsync(RunOnMainThreadAsync);
    }

#if ANDROID
    [Fact]
    public Task RealAnimatedModalDismissalSurvivesFailedPresentation() =>
        MainThread.InvokeOnMainThreadAsync(async () =>
        {
            var window = Assert.Single(Assert.IsAssignableFrom<Application>(Application.Current).Windows);
            Page? originalPage = window.Page;
            var factory = new InstrumentedRoutePageFactory();
            var presenter = new MauiNavigationPresenter(factory);
            var home = new RouteEntry("home", new PlatformHomeRoute());
            var cart = new RouteEntry("cart", new PlatformDetailRoute("cart"));
            var detail = new RouteEntry("detail", new PlatformDetailRoute("detail"));
            var cartModal = new ModalNode("cart", cart);
            NavigationState homeState = State([home]);
            NavigationState original = State([home], cartModal);
            Task<Page>? nativePop = null;
            var reconciliations = new List<NavigationReconciliation>();
            var reconciled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            presenter.ReconciliationRequested += (_, args) =>
            {
                reconciliations.Add(args.Reconciliation);
                reconciled.TrySetResult();
            };

            try
            {
                await presenter.AttachWindowAsync(window);
                await presenter.ApplyAsync(new NavigationPlan(homeState), Context(home.Route, NavigationState.Empty));
                var root = Assert.IsType<NavigationPage>(window.Page);
                await WaitForAndroidPageAsync(root);
                await presenter.ApplyAsync(new NavigationPlan(original), Context(cart.Route, homeState));
                Page cartPage = Assert.Single(window.Navigation.ModalStack);
                await WaitForAndroidPageAsync(cartPage);

                // Start a real pop after the presenter has snapshotted cart. Fail immediately while the
                // Android dialog is animating out and MAUI has yet to raise Window.ModalPopped.
                var failure = new InvalidOperationException("Injected presentation failure during Android modal pop.");
                factory.BeforeCreatePageAsync = _ =>
                {
                    nativePop = window.Navigation.PopModalAsync(animated: true);
                    Assert.False(nativePop.IsCompleted);
                    Assert.Empty(window.Navigation.ModalStack);
                    throw failure;
                };
                var observed = await Assert.ThrowsAsync<InvalidOperationException>(() => presenter.ApplyAsync(
                    new NavigationPlan(State([home, detail], cartModal)),
                    Context(detail.Route, original)).AsTask());
                Assert.Same(failure, observed);
                Assert.Same(cartPage, await nativePop!.WaitAsync(TimeSpan.FromSeconds(5)));
                await reconciled.Task.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.Same(root, window.Page);
                Assert.Equal(home.Id, MauiPresentationMetadata.GetRouteEntryId(Assert.Single(root.Navigation.NavigationStack)));
                Assert.Empty(window.Navigation.ModalStack);
                var reconciliation = Assert.Single(reconciliations);
                Assert.Equal(NavigationReconciliationSource.ModalDismissed, reconciliation.Source);
                Assert.Empty(Assert.IsType<WindowNode>(reconciliation.TargetState.ActiveWindow).Modals);
                Assert.Equal(1, factory.ReleaseCountFor(cartPage));
            }
            finally
            {
                await presenter.StartShutdown();
                window.Page = originalPage;
            }

            static NavigationState State(RouteEntry[] entries, params ModalNode[] modals) =>
                new([new WindowNode("main", new StackNode("main-stack", entries), modals)], "main");

            static NavigationPresentationContext Context(AppRoute route, NavigationState current) =>
                new(RouterNavigationRequest.FromRoute(route, NavigationRequestSource.Test),
                    route, current, Guid.NewGuid().ToString("N"));
        });

    private static async Task WaitForAndroidPageAsync(Page page)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (page.Handler?.PlatformView is not Android.Views.View { IsAttachedToWindow: true, IsShown: true })
            await Task.Delay(50, timeout.Token);
    }
#endif

    [Fact]
    public Task OffMainNavigationWhosePageCreatedHookReentersFailsPromptly()
    {
        return MainThread.InvokeOnMainThreadAsync(async () =>
        {
            Assert.True(MainThread.IsMainThread);

            var window = new Window(new ContentPage());
            var lifecycleHook = new ReentrantNavigationLifecycleHook();
            ServiceProvider provider = CreateServices(lifecycleHook);

            try
            {
                IAppNavStartupService startup = provider.GetRequiredService<IAppNavStartupService>();
                IRouterNavigator navigator = provider.GetRequiredService<IRouterNavigator>();
                lifecycleHook.Navigator = navigator;
                AppNavStartupResult startupResult = await startup.StartAsync(window, "main");
                Assert.Equal(AppNavStartupOutcome.FallbackNavigated, startupResult.Outcome);
                Page? committedPage = window.Page;
                using var deadlockFuse = new CancellationTokenSource(TimeSpan.FromSeconds(5));

                InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    Task.Run(async () =>
                    {
                        Assert.False(MainThread.IsMainThread);
                        await navigator.NavigateAsync(new PlatformDetailRoute("outer"), deadlockFuse.Token);
                    }));

                Assert.Contains("Reentrant router operations are not supported", exception.Message,
                    StringComparison.Ordinal);
                Assert.Equal(1, lifecycleHook.CreatedCalls);
                Assert.True(lifecycleHook.CreatedOnMainThread);
                AssertLogicalStack(navigator, typeof(PlatformHomeRoute));
                AssertHistory(navigator.History, 1, typeof(PlatformHomeRoute));
                Assert.Same(committedPage, window.Page);
            }
            finally
            {
                await provider.DisposeAsync();
                Assert.True(MainThread.IsMainThread);
            }
        });
    }

    [Fact]
    public Task PageReleasedHookReentryDoesNotRollbackTheCommittedPresentation()
    {
        return MainThread.InvokeOnMainThreadAsync(async () =>
        {
            Assert.True(MainThread.IsMainThread);

            var window = new Window(new ContentPage());
            var lifecycleHook = new ReentrantReleaseNavigationLifecycleHook();
            ServiceProvider provider = CreateServices(lifecycleHook);

            try
            {
                IAppNavStartupService startup = provider.GetRequiredService<IAppNavStartupService>();
                IRouterNavigator navigator = provider.GetRequiredService<IRouterNavigator>();
                lifecycleHook.Navigator = navigator;
                AppNavStartupResult startupResult = await startup.StartAsync(window, "main");
                Assert.Equal(AppNavStartupOutcome.FallbackNavigated, startupResult.Outcome);

                await navigator.NavigateAsync(new PlatformDetailRoute("retired"));
                var navigationPage = Assert.IsType<NavigationPage>(window.Page);
                var retiredPage = Assert.IsType<PlatformDetailPage>(navigationPage.CurrentPage);
                RouteEntryLeaseRegistry leases = provider.GetRequiredService<RouteEntryLeaseRegistry>();
                Assert.True(leases.TryGet("detail-retired", out RouteEntryLease? retiredLease));

                NavigationResult result = await navigator
                    .NavigateAsync(new PlatformHomeRoute())
                    .AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(5));
                // The commit drops the detail occurrence; its lease releases the scope asynchronously on this thread.
                await retiredLease.Released.WaitAsync(TimeSpan.FromSeconds(5));

                InvalidOperationException reentryFailure = Assert.IsType<InvalidOperationException>(
                    lifecycleHook.ReentryFailure);
                Assert.Contains("Reentrant router operations are not supported", reentryFailure.Message,
                    StringComparison.Ordinal);
                Assert.Equal(1, lifecycleHook.ReleaseCalls);
                Assert.Equal(new PlatformHomeRoute(), result.Route);
                AssertLogicalStack(navigator, typeof(PlatformHomeRoute));
                AssertHistory(navigator.History, 3, typeof(PlatformHomeRoute));
                Assert.Single(navigationPage.Navigation.NavigationStack);
                Assert.DoesNotContain(retiredPage, navigationPage.Navigation.NavigationStack);
                Assert.Equal(1, retiredPage.Scope.DisposeCount);

                await navigator.NavigateAsync(new PlatformDetailRoute("later"));
                Assert.NotSame(retiredPage, Assert.IsType<PlatformDetailPage>(navigationPage.CurrentPage));
            }
            finally
            {
                await provider.DisposeAsync();
                Assert.True(MainThread.IsMainThread);
            }
        });
    }

    private static async Task RunOnMainThreadAsync()
    {
        Assert.True(MainThread.IsMainThread);

        Application app = Assert.IsAssignableFrom<Application>(Application.Current);
        Window window = Assert.Single(app.Windows);
        Page? originalPage = window.Page;

        ServiceProvider provider = CreateServices();
        PlatformPageScope? homeScope = null;
        PlatformPageScope? detailScope = null;

        try
        {
            IAppNavStartupService startup = provider.GetRequiredService<IAppNavStartupService>();
            IRouterNavigator navigator = provider.GetRequiredService<IRouterNavigator>();

            AppNavStartupResult startupResult = await startup.StartAsync(window, "main");

            Assert.True(MainThread.IsMainThread);
            Assert.Equal(AppNavStartupOutcome.FallbackNavigated, startupResult.Outcome);
            StackNode startupStack = AssertLogicalStack(navigator, typeof(PlatformHomeRoute));
            Assert.Equal("home", Assert.Single(startupStack.Entries).Id);

            var nativeStack = Assert.IsType<NavigationPage>(window.Page);
            var homePage = Assert.IsType<PlatformHomePage>(Assert.Single(nativeStack.Navigation.NavigationStack));
            homeScope = homePage.Scope;
            Assert.Equal(0, homeScope.DisposeCount);
            AssertHistory(navigator.History, 1, typeof(PlatformHomeRoute));

            await navigator.NavigateAsync(new PlatformDetailRoute("one"));

            Assert.True(MainThread.IsMainThread);
            StackNode detailStack = AssertLogicalStack(
                navigator,
                typeof(PlatformHomeRoute),
                typeof(PlatformDetailRoute));
            Assert.Equal(new[] { "home", "detail-one" }, detailStack.Entries.Select(entry => entry.Id));
            Assert.Same(nativeStack, window.Page);
            Assert.Collection(
                nativeStack.Navigation.NavigationStack,
                page => Assert.Same(homePage, page),
                page => detailScope = Assert.IsType<PlatformDetailPage>(page).Scope);
            Assert.NotNull(detailScope);
            Assert.Equal(0, detailScope!.DisposeCount);
            AssertHistory(navigator.History, 2, typeof(PlatformDetailRoute));

            RouteEntryLeaseRegistry leases = provider.GetRequiredService<RouteEntryLeaseRegistry>();
            Assert.True(leases.TryGet("detail-one", out RouteEntryLease? detailLease));

            BackNavigationResult backResult = await navigator.BackAsync("main");
            // Back's commit drops the detail occurrence; its lease releases the page scope on the main thread.
            await detailLease.Released.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.True(MainThread.IsMainThread);
            Assert.Equal(BackNavigationStatus.Completed, backResult.Status);
            Assert.Equal(NavigationPlanKind.Back, backResult.NavigationResult?.Plan.Kind);
            StackNode backStack = AssertLogicalStack(navigator, typeof(PlatformHomeRoute));
            Assert.Equal("home", Assert.Single(backStack.Entries).Id);
            Assert.Same(homePage, Assert.Single(nativeStack.Navigation.NavigationStack));
            AssertHistory(navigator.History, 3, typeof(PlatformHomeRoute));
            Assert.Equal(1, detailScope.DisposeCount);
            Assert.Equal(0, homeScope.DisposeCount);
            Assert.False(leases.TryGet("detail-one", out _));
            Assert.True(leases.TryGet("home", out RouteEntryLease? homeLease));
            Assert.True(homeLease.IsCommitted);
            Assert.False(homeLease.IsRetired);
        }
        finally
        {
            await provider.DisposeAsync();
            Assert.True(MainThread.IsMainThread);
            window.Page = originalPage;
        }

        Assert.Equal(1, detailScope?.DisposeCount);
        Assert.Equal(1, homeScope?.DisposeCount);
    }

    private static ServiceProvider CreateServices(IMauiRoutePageLifecycleHook? lifecycleHook = null)
    {
        var services = new ServiceCollection();
        services.AddScoped<PlatformPageScope>();
        if (lifecycleHook is not null)
            services.AddSingleton(lifecycleHook);

        services.AddAppNavStartup(options =>
        {
            options.AppLinkGracePeriod = TimeSpan.Zero;
            options.FallbackRouteFactory = static (_, _) =>
                ValueTask.FromResult<AppRoute?>(new PlatformHomeRoute());
        });
        services.AddAppNav(
            RouteTable.Create(routes =>
            {
                routes.MapRoute<PlatformHomeRoute>("/platform/home");
                routes.MapRoute<PlatformDetailRoute>("/platform/details/{id}");
            }),
            CreateModel(),
            pages =>
            {
                pages.MapPage<PlatformHomeRoute>((serviceProvider, _) =>
                    new PlatformHomePage(serviceProvider.GetRequiredService<PlatformPageScope>()));
                pages.MapPage<PlatformDetailRoute>((serviceProvider, _) =>
                    new PlatformDetailPage(serviceProvider.GetRequiredService<PlatformPageScope>()));
            });

        return services.BuildServiceProvider();
    }

    private static StackNavigationModel<AppRoute> CreateModel()
    {
        return StackNavigationModel<AppRoute>.Create(builder =>
        {
            builder.CanonicalSurface("main", "main-stack");
            builder.Map<PlatformHomeRoute>(recipe => recipe
                .EntryId(_ => "home")
                .ScopeKey(_ => "platform"));
            builder.Map<PlatformDetailRoute>(recipe => recipe
                .EntryId(route => $"detail-{route.Id}")
                .ScopeKey(_ => "platform")
                .Canonical((route, metadata) =>
                [
                    new StackRouteStep<AppRoute>(new PlatformHomeRoute()),
                    new StackRouteStep<AppRoute>(route, metadata)
                ]));
        });
    }

    private static StackNode AssertLogicalStack(
        IRouterNavigator navigator,
        params Type[] expectedRouteTypes)
    {
        Assert.Equal("main", navigator.CurrentState.ActiveWindowId);
        WindowNode window = Assert.IsType<WindowNode>(navigator.CurrentState.ActiveWindow);
        Assert.Equal("main", window.Id);
        var stack = Assert.IsType<StackNode>(window.Root);
        Assert.Equal("main-stack", stack.Id);
        Assert.Equal(expectedRouteTypes, stack.Entries.Select(entry => entry.Route.GetType()));
        return stack;
    }

    private static void AssertHistory(
        NavigationHistory history,
        int expectedCount,
        Type expectedCurrentRouteType)
    {
        Assert.Equal(expectedCount, history.Entries.Count);
        Assert.IsType(expectedCurrentRouteType, history.Current?.Route);
    }

    private abstract record PlatformRoute : AppRoute;

    private sealed record PlatformHomeRoute : PlatformRoute;

    private sealed record PlatformDetailRoute(string Id) : PlatformRoute;

    private sealed class PlatformHomePage(PlatformPageScope scope) : ContentPage
    {
        public PlatformPageScope Scope { get; } = scope;
    }

    private sealed class PlatformDetailPage(PlatformPageScope scope) : ContentPage
    {
        public PlatformPageScope Scope { get; } = scope;
    }

    private sealed class PlatformPageScope : IDisposable
    {
        public int DisposeCount { get; private set; }

        public void Dispose()
        {
            DisposeCount++;
        }
    }

    private sealed class ReentrantNavigationLifecycleHook : IMauiRoutePageLifecycleHook
    {
        private int _createdCalls;

        public IRouterNavigator Navigator { private get; set; } = null!;

        public int CreatedCalls => Volatile.Read(ref _createdCalls);

        public bool CreatedOnMainThread { get; private set; }

        public async ValueTask OnPageCreatedAsync(
            Page page,
            RouteEntry entry,
            CancellationToken cancellationToken = default)
        {
            if (entry.Route is not PlatformDetailRoute)
                return;

            Interlocked.Increment(ref _createdCalls);
            await Task.Yield();
            CreatedOnMainThread = MainThread.IsMainThread;
            await Navigator.NavigateAsync(new PlatformDetailRoute("nested"), cancellationToken);
        }

        public ValueTask OnPageUpdatedAsync(
            Page page,
            RouteEntry entry,
            MauiRoutePageUpdateContext context,
            CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask OnPageReleasedAsync(Page page, CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ReentrantReleaseNavigationLifecycleHook : IMauiRoutePageLifecycleHook
    {
        private int _releaseCalls;

        public IRouterNavigator Navigator { private get; set; } = null!;

        public int ReleaseCalls => Volatile.Read(ref _releaseCalls);

        public Exception? ReentryFailure { get; private set; }

        public ValueTask OnPageCreatedAsync(
            Page page,
            RouteEntry entry,
            CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask OnPageUpdatedAsync(
            Page page,
            RouteEntry entry,
            MauiRoutePageUpdateContext context,
            CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }

        public async ValueTask OnPageReleasedAsync(Page page, CancellationToken cancellationToken = default)
        {
            if (page is not PlatformDetailPage || Interlocked.Increment(ref _releaseCalls) != 1)
                return;

            try
            {
                await Task.Yield();
                await Navigator.NavigateAsync(new PlatformDetailRoute("nested"), cancellationToken);
            }
            catch (Exception ex)
            {
                ReentryFailure = ex;
                throw;
            }
        }
    }
}
#endif
