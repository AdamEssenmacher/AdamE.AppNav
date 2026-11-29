using AdamE.AppNav.Back;
using AdamE.AppNav.Diagnostics;
using AdamE.AppNav.History;
using AdamE.AppNav.Leases;
using AdamE.AppNav.Maui.AppLinks;
using AdamE.AppNav.Maui.DependencyInjection;
using AdamE.AppNav.Maui.Requests;
using AdamE.AppNav.Navigation;
using AdamE.AppNav.Plans;
using AdamE.AppNav.Planning;
using AdamE.AppNav.Policies;
using AdamE.AppNav.Presentation;
using AdamE.AppNav.Requests;
using AdamE.AppNav.Routing;
using AdamE.AppNav.State;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Maui.Controls;

namespace AdamE.AppNav.Maui.Tests;

[Collection(ExternalNavigationBridgeTestCollection.Name)]
public sealed class AppNavNavigatorRegistrationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AddAppNavMauiPresentationComposesRegardlessOfRegistrationOrder(bool presentationFirst)
    {
        var services = new ServiceCollection();
        void AddPresentation() => services.AddAppNavMauiPresentation(options =>
            options.MapBranchHost(
                "store",
                new MauiFlyoutBranchHostFactory("Store", FlyoutLayoutBehavior.Popover, false)));
        void AddRuntime() => services.AddAppNav<ThrowingPlanner>(
            Routes(),
            pages => pages.MapPage<TestRoute>((_, _) => new TestPage()));

        if (presentationFirst)
        {
            AddPresentation();
            AddRuntime();
        }
        else
        {
            AddRuntime();
            AddPresentation();
        }

        using ServiceProvider provider = services.BuildServiceProvider();
        MauiRoutePresentationOptions resolved = provider.GetRequiredService<MauiRoutePresentationOptions>();
        Assert.True(resolved.TryGetBranchHost("store", out MauiBranchHostRegistration? registration));
        var flyout = Assert.IsType<MauiFlyoutBranchHostFactory>(registration.Factory);
        Assert.Equal(MauiBranchHostPlacement.WindowRoot, flyout.SupportedPlacements);
    }

    [Fact]
    public void BranchHostPresentationConfigurationRejectsInvalidAndDuplicateMappingsImmediately()
    {
        var options = new MauiNavigationPresentationOptions();
        Assert.Throws<ArgumentException>(() => options.MapBranchHost(" ", new MauiFlyoutBranchHostFactory("Store")));
        Assert.Throws<ArgumentNullException>(() => options.MapBranchHost("store", null!));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            options.MapBranchHost("none", new TestBranchHostFactory(MauiBranchHostPlacement.None)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            options.MapBranchHost("unknown", new TestBranchHostFactory((MauiBranchHostPlacement)8)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new MauiFlyoutBranchHostFactory("Store", (FlyoutLayoutBehavior)999));
        options.MapBranchHost("store", new MauiFlyoutBranchHostFactory("Store"));
        Assert.Throws<InvalidOperationException>(() =>
            options.MapBranchHost("store", new MauiFlyoutBranchHostFactory("Other")));

        var services = new ServiceCollection();
        services.AddAppNavMauiPresentation(value => value.MapBranchHost("store", new MauiFlyoutBranchHostFactory("Store")));
        Assert.Throws<InvalidOperationException>(() =>
            services.AddAppNavMauiPresentation(value => value.MapBranchHost("store", new MauiFlyoutBranchHostFactory("Other"))));
    }

    [Fact]
    public void BranchHostConfigurationAcceptsBuiltInTabsAndCustomFactories()
    {
        var options = new MauiNavigationPresentationOptions();
        options.MapBranchHost("tabs", new MauiTabbedBranchHostFactory());
        options.MapBranchHost("custom", new TestBranchHostFactory());

        Assert.True(options.BranchHosts.ContainsKey("tabs"));
        Assert.True(options.BranchHosts.ContainsKey("custom"));
        Assert.Equal(
            MauiBranchHostPlacement.All,
            options.BranchHosts["tabs"].Factory.SupportedPlacements);
    }

    [Fact]
    public void AddAppNavRegistersDefaultPresentationPolicyAndPreservesApplicationReplacement()
    {
        var defaultServices = new ServiceCollection();
        defaultServices.AddAppNav<ThrowingPlanner>(Routes());
        using ServiceProvider defaultProvider = defaultServices.BuildServiceProvider();
        Assert.IsType<DefaultMauiPresentationOperationPolicy>(
            defaultProvider.GetRequiredService<IMauiPresentationOperationPolicy>());

        var replacement = new SuppressingPresentationPolicy();
        var replacedServices = new ServiceCollection();
        replacedServices.AddSingleton<IMauiPresentationOperationPolicy>(replacement);
        replacedServices.AddAppNav<ThrowingPlanner>(Routes());
        using ServiceProvider replacedProvider = replacedServices.BuildServiceProvider();
        Assert.Same(replacement, replacedProvider.GetRequiredService<IMauiPresentationOperationPolicy>());
    }

    [Fact]
    public void AddAppNavDiagnosticsConfiguresResolvedSingletonRegardlessOfRegistrationOrder()
    {
        var services = new ServiceCollection();
        services.AddAppNav<ThrowingPlanner>(
            Routes(),
            pages => pages.MapPage<TestRoute>((_, _) => new TestPage()));
        services.AddAppNavDiagnostics(options =>
            options.DataMode = NavigationDiagnosticDataMode.Full);
        using ServiceProvider provider = services.BuildServiceProvider();
        NavigationDiagnosticEvent? observed = null;
        NavigationDiagnostics diagnostics = provider.GetRequiredService<NavigationDiagnostics>();
        diagnostics.EventWritten += (_, diagnosticEvent) => observed = diagnosticEvent;

        diagnostics.Write(
            NavigationDiagnosticEventKind.AppLinkReceived,
            "operation",
            "full-message",
            new Dictionary<string, object?>
            {
                [NavigationDiagnosticDataKeys.Uri] = "https://example.com/path?token=visible"
            });

        Assert.NotNull(observed);
        Assert.Equal("full-message", observed!.Message);
        Assert.Contains("token=visible", observed.Data[NavigationDiagnosticDataKeys.Uri]!.ToString());
        Assert.False(typeof(IDisposable).IsAssignableFrom(typeof(MauiNavigationPresenter)));
    }

    [Fact]
    public void AddAppNavRegistersBlessedRuntimeAbstractions()
    {
        var services = new ServiceCollection();

        services.AddAppNav<ThrowingPlanner>(
            Routes(),
            pages => pages.MapPage<TestRoute>((_, _) => new TestPage()));

        using var provider = services.BuildServiceProvider();
        var runtime = provider.GetRequiredService<IAppNavRuntime>();
        var navigator = provider.GetRequiredService<IRouterNavigator>();
        var windowAttachment = provider.GetRequiredService<IMauiWindowAttachment>();
        var presenter = provider.GetRequiredService<MauiNavigationPresenter>();
        var presentationState = provider.GetRequiredService<IMauiPresentationState>();
        var routePresentationNavigator = provider.GetRequiredService<IMauiRoutePresentationNavigator>();
        var dispatcher = provider.GetRequiredService<IMauiExternalNavigationDispatcher>();

        Assert.Same(runtime, navigator);
        Assert.Same(runtime, windowAttachment);
        Assert.Same(presenter, presentationState);
        Assert.Same(presenter, routePresentationNavigator);
        Assert.NotNull(dispatcher);
    }

    [Fact]
    public void AddAppNavModelOverloadRegistersStandardPlanner()
    {
        var services = new ServiceCollection();
        var model = StackNavigationModel<TestRoute>.Create(builder =>
        {
            builder.CanonicalSurface("main", "main-stack");
            builder.Map<TestRoute>(route => route.EntryId(value => value.Id));
        });

        services.AddAppNav(
            Routes(),
            model,
            pages => pages.MapPage<TestRoute>((_, _) => new TestPage()));

        using var provider = services.BuildServiceProvider();

        Assert.Same(model, provider.GetRequiredService<INavigationModel<TestRoute>>());
        Assert.IsType<NavigationModelPlanner<TestRoute>>(
            provider.GetRequiredService<IAppNavigationPlanner>());
    }

    [Fact]
    public async Task AddAppNavPlannerOverloadAppliesConfiguredFallbackAndHistoryLimit()
    {
        var services = new ServiceCollection();
        AppNavNavigatorOptions? configuredOptions = null;
        var configureCount = 0;

        services.AddAppNav<CapturingPlanner>(
            Routes(),
            pages => pages.MapPage<TestRoute>((_, _) => new TestPage()),
            options =>
            {
                configureCount++;
                configuredOptions = options;
                options.FallbackRouteFactory = context =>
                    new TestRoute($"fallback:{context.Request.Uri!.AbsolutePath}");
                options.MaxHistoryEntries = 2;
            });

        Assert.Equal(1, configureCount);
        Assert.NotNull(configuredOptions);

        using var provider = services.BuildServiceProvider();
        var navigator = provider.GetRequiredService<IRouterNavigator>();
        var planner = Assert.IsType<CapturingPlanner>(provider.GetRequiredService<IAppNavigationPlanner>());

        NavigationResult fallbackResult = await navigator.NavigateAsync(RouterNavigationRequest.FromUri(
            new Uri("https://example.com/missing"),
            NavigationRequestSource.Test));
        await navigator.NavigateAsync(RouterNavigationRequest.FromRoute(
            new TestRoute("one"),
            NavigationRequestSource.Test));
        await navigator.NavigateAsync(RouterNavigationRequest.FromRoute(
            new TestRoute("two"),
            NavigationRequestSource.Test));

        Assert.Equal(new TestRoute("fallback:/missing"), fallbackResult.Route);
        Assert.Equal(new TestRoute("two"), planner.LastRoute);
        Assert.Equal(
            [new TestRoute("one"), new TestRoute("two")],
            navigator.History.Entries.Select(entry => entry.Route));
    }

    [Fact]
    public async Task AddAppNavModelOverloadAppliesConfiguredRedirectLimit()
    {
        var services = new ServiceCollection();
        var policy = new RedirectingPolicy();
        services.AddSingleton<INavigationRequestPolicy>(policy);
        var model = StackNavigationModel<TestRoute>.Create(builder =>
        {
            builder.CanonicalSurface("main", "main-stack");
            builder.Map<TestRoute>(route => route.EntryId(value => value.Id));
        });

        services.AddAppNav(
            Routes(),
            model,
            pages => pages.MapPage<TestRoute>((_, _) => new TestPage()),
            options => options.MaxRedirects = 0);

        using var provider = services.BuildServiceProvider();
        var navigator = provider.GetRequiredService<IRouterNavigator>();

        RouteRedirectLoopException exception = await Assert.ThrowsAsync<RouteRedirectLoopException>(() =>
            navigator.NavigateAsync(RouterNavigationRequest.FromRoute(
                new TestRoute("source"),
                NavigationRequestSource.Test)).AsTask());

        Assert.Contains("MaxRedirects is 0", exception.Message, StringComparison.Ordinal);
        Assert.Equal(1, policy.ApplyCount);
    }

    [Fact]
    public async Task AddAppNavWithoutNavigatorConfigurationUsesDefaultOptions()
    {
        var defaults = new AppNavNavigatorOptions();
        Assert.Null(defaults.FallbackRouteFactory);
        Assert.Equal(16, defaults.MaxRedirects);
        Assert.Equal(128, defaults.MaxHistoryEntries);

        var services = new ServiceCollection();
        services.AddAppNav<ThrowingPlanner>(
            Routes(),
            pages => pages.MapPage<TestRoute>((_, _) => new TestPage()));

        using var provider = services.BuildServiceProvider();
        var navigator = provider.GetRequiredService<IRouterNavigator>();

        await Assert.ThrowsAsync<RouteNotMatchedException>(() => navigator.NavigateAsync(
            RouterNavigationRequest.FromUri(
                new Uri("https://example.com/missing"),
                NavigationRequestSource.Test)).AsTask());
    }

    [Fact]
    public void AddAppNavOverloadsRejectNegativeNavigatorLimitsBeforeMutatingServices()
    {
        var plannerServices = new ServiceCollection();
        int plannerRegistrationCount = plannerServices.Count;

        ArgumentOutOfRangeException redirectsException = Assert.Throws<ArgumentOutOfRangeException>(() =>
            plannerServices.AddAppNav<ThrowingPlanner>(
                Routes(),
                configurePages: null,
                configureNavigator: options => options.MaxRedirects = -1));

        Assert.Equal(nameof(AppNavNavigatorOptions.MaxRedirects), redirectsException.ParamName);
        Assert.Equal(plannerRegistrationCount, plannerServices.Count);

        var modelServices = new ServiceCollection();
        var model = StackNavigationModel<TestRoute>.Create(builder =>
        {
            builder.CanonicalSurface("main", "main-stack");
            builder.Map<TestRoute>(route => route.EntryId(value => value.Id));
        });
        int modelRegistrationCount = modelServices.Count;

        ArgumentOutOfRangeException historyException = Assert.Throws<ArgumentOutOfRangeException>(() =>
            modelServices.AddAppNav(
                Routes(),
                model,
                configurePages: null,
                configureNavigator: options => options.MaxHistoryEntries = -1));

        Assert.Equal(nameof(AppNavNavigatorOptions.MaxHistoryEntries), historyException.ParamName);
        Assert.Equal(modelRegistrationCount, modelServices.Count);
    }

    [Fact]
    public void AddAppNavRejectsPreRegisteredRouterNavigatorBeforeMutatingServices()
    {
        var services = new ServiceCollection();
        var navigator = new RecordingRouterNavigator();
        services.AddSingleton<IRouterNavigator>(navigator);
        int initialRegistrationCount = services.Count;

        var exception = Assert.Throws<AppNavigationConfigurationException>(() =>
            services.AddAppNav<ThrowingPlanner>(
                Routes(),
                pages => pages.MapPage<TestRoute>((_, _) => new TestPage())));

        Assert.Equal(initialRegistrationCount, services.Count);
        Assert.Contains(nameof(IRouterNavigator), exception.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(RouterNavigatorFactory), exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AddAppNavModelOverloadRejectsPreRegisteredRouterNavigatorBeforeMutatingServices()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IRouterNavigator>(new RecordingRouterNavigator());
        int initialRegistrationCount = services.Count;
        var model = StackNavigationModel<TestRoute>.Create(builder =>
        {
            builder.CanonicalSurface("main", "main-stack");
            builder.Map<TestRoute>(route => route.EntryId(value => value.Id));
        });

        var exception = Assert.Throws<AppNavigationConfigurationException>(() =>
            services.AddAppNav(
                Routes(),
                model,
                pages => pages.MapPage<TestRoute>((_, _) => new TestPage())));

        Assert.Equal(initialRegistrationCount, services.Count);
        Assert.Contains(nameof(IRouterNavigator), exception.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(RouterNavigatorFactory), exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AddAppNavAllowsKeyedRouterNavigatorAlongsideOwnedRuntime()
    {
        var services = new ServiceCollection();
        var keyedNavigator = new RecordingRouterNavigator();
        services.AddKeyedSingleton<IRouterNavigator>("alternate", keyedNavigator);

        services.AddAppNav<ThrowingPlanner>(
            Routes(),
            pages => pages.MapPage<TestRoute>((_, _) => new TestPage()));

        using var provider = services.BuildServiceProvider();
        IAppNavRuntime runtime = provider.GetRequiredService<IAppNavRuntime>();

        Assert.Same(runtime, provider.GetRequiredService<IRouterNavigator>());
        Assert.Same(runtime, provider.GetRequiredService<IMauiWindowAttachment>());
        Assert.Same(
            keyedNavigator,
            provider.GetRequiredKeyedService<IRouterNavigator>("alternate"));
    }

    [Fact]
    public async Task AddAppNavDiscoversTransformersPoliciesAndBackNavigatorFromDi()
    {
        var services = new ServiceCollection();
        var requestTransformer = new RecordingRequestTransformer();
        var requestPolicy = new RecordingRequestPolicy();
        var backNavigator = new RecordingBackNavigator();
        services.AddSingleton<INavigationRequestTransformer>(requestTransformer);
        services.AddSingleton<INavigationRequestPolicy>(requestPolicy);
        services.AddSingleton<IBackNavigator>(backNavigator);

        services.AddAppNav<RecordingPlanner>(
            Routes(),
            pages => pages.MapPage<TestRoute>((_, _) => new TestPage()));

        using var provider = services.BuildServiceProvider();
        var navigator = provider.GetRequiredService<IRouterNavigator>();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            navigator.NavigateAsync(RouterNavigationRequest.FromRoute(
                new TestRoute("registered"), NavigationRequestSource.Test)).AsTask());
        await navigator.BackAsync();

        Assert.Equal(RecordingRequestPolicy.ExceptionMessage, exception.Message);
        Assert.Equal(1, requestTransformer.TransformCount);
        Assert.Equal(1, requestPolicy.ApplyCount);
        Assert.Equal(1, backNavigator.CreateCount);
    }

    [Fact]
    public async Task AddAppNavDiscoversBackPoliciesInDiOrderAndRegistersHostBackDispatcher()
    {
        var calls = new List<string>();
        var services = new ServiceCollection();
        services.AddSingleton<IBackNavigationPolicy>(new RecordingBackPolicy("first", calls));
        services.AddSingleton<IBackNavigationPolicy>(new RecordingBackPolicy("second", calls));
        services.AddSingleton<IBackNavigator>(new FixedBackNavigator());
        services.AddAppNav<PagePlanner>(
            Routes(),
            pages => pages.MapPage<TestRoute>((_, _) => new TestPage()));

        await using var provider = services.BuildServiceProvider();
        var navigator = provider.GetRequiredService<IRouterNavigator>();
        await navigator.NavigateAsync(new TestRoute("registered"));

        BackNavigationResult result = await navigator.BackAsync();

        Assert.Equal(BackNavigationStatus.Completed, result.Status);
        Assert.Equal(["first", "second"], calls);
        Assert.Same(
            provider.GetRequiredService<IMauiHostBackDispatcher>(),
            provider.GetRequiredService<IMauiHostBackDispatcher>());
    }

    [Fact]
    public async Task ReentrantDisposeAsyncLeavesRegisteredRuntimeAndPresenterUsable()
    {
        var services = new ServiceCollection();
        var policy = new ReentrantDisposalPolicy();
        services.AddSingleton<INavigationRequestPolicy>(policy);
        services.AddAppNav<PagePlanner>(
            Routes(),
            pages => pages.MapPage<TestRoute>((_, _) => new TestPage()));

        using ServiceProvider provider = services.BuildServiceProvider();
        IRouterNavigator navigator = provider.GetRequiredService<IRouterNavigator>();
        IAppNavRuntime runtime = provider.GetRequiredService<IAppNavRuntime>();

        policy.NavigatorToDispose = navigator;
        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => navigator.NavigateAsync(new TestRoute("reentrant")).AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains(nameof(IRouterNavigator.DisposeAsync), exception.Message, StringComparison.Ordinal);
        Assert.False(runtime.IsDisposed);

        policy.NavigatorToDispose = null;
        NavigationResult result = await navigator.NavigateAsync(new TestRoute("later"))
            .AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(result.Presented);
        Assert.Equal(new TestRoute("later"), result.Route);

        await navigator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(runtime.IsDisposed);
    }

    [Fact]
    public async Task ServiceProviderDisposalShutsDownFactoryCreatedNavigator()
    {
        var services = new ServiceCollection();
        services.AddAppNav<RecordingPlanner>(
            Routes(),
            pages => pages.MapPage<TestRoute>((_, _) => new TestPage()));
        ServiceProvider provider = services.BuildServiceProvider();
        var navigator = provider.GetRequiredService<IRouterNavigator>();

        provider.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => navigator
            .NavigateAsync(RouterNavigationRequest.FromRoute(
                new TestRoute("disposed"), NavigationRequestSource.Test))
            .AsTask());
    }

    [Fact]
    public async Task FailedPresentationReleasesTheEntryScopeThroughCoreAbandonment()
    {
        var markers = new List<AsyncDisposeMarker>();
        var services = new ServiceCollection();
        services.AddScoped<AsyncDisposeMarker>();
        services.AddAppNav<PagePlanner>(
            Routes(),
            pages => pages.MapPage<TestRoute>((pageServices, _) =>
            {
                markers.Add(pageServices.GetRequiredService<AsyncDisposeMarker>());
                throw new InvalidOperationException("Injected page construction failure.");
            }));
        await using ServiceProvider provider = services.BuildServiceProvider();
        var navigator = provider.GetRequiredService<IRouterNavigator>();
        var leases = provider.GetRequiredService<RouteEntryLeaseRegistry>();

        await Assert.ThrowsAnyAsync<Exception>(() => navigator
            .NavigateAsync(RouterNavigationRequest.FromRoute(new TestRoute("failing"), NavigationRequestSource.Test))
            .AsTask());

        AsyncDisposeMarker marker = Assert.Single(markers);
        Assert.False(leases.TryGet("page", out _));
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (marker.DisposeCount == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        Assert.Equal(1, marker.DisposeCount);
        Assert.Same(NavigationState.Empty, navigator.CurrentState);
    }

    [Fact]
    public async Task AsyncServiceProviderDisposalWaitsForPresenterPageScopeCleanup()
    {
        var services = new ServiceCollection();
        services.AddScoped<AsyncDisposeMarker>();
        services.AddTransient<AsyncDisposePage>();
        services.AddAppNav<PagePlanner>(
            Routes(),
            pages => pages.MapPageFromServices<TestRoute, AsyncDisposePage>());
        ServiceProvider provider = services.BuildServiceProvider();
        var navigator = provider.GetRequiredService<IRouterNavigator>();
        var presenter = provider.GetRequiredService<MauiNavigationPresenter>();
        await navigator.NavigateAsync(RouterNavigationRequest.FromRoute(
            new TestRoute("owned"), NavigationRequestSource.Test));
        AsyncDisposeMarker marker = Assert.IsType<AsyncDisposePage>(
            Assert.IsType<NavigationPage>(presenter.CurrentPage).CurrentPage).Marker;

        await provider.DisposeAsync();

        Assert.Equal(1, marker.DisposeCount);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => navigator
            .NavigateAsync(RouterNavigationRequest.FromRoute(
                new TestRoute("disposed"), NavigationRequestSource.Test))
            .AsTask());
    }

    [Fact]
    public async Task ResolvingPresentationSurfaceCreatesRuntimeThatOwnsPresenterShutdown()
    {
        var services = new ServiceCollection();
        services.AddAppNav<RecordingPlanner>(
            Routes(),
            pages => pages.MapPage<TestRoute>((_, _) => new TestPage()));
        ServiceProvider provider = services.BuildServiceProvider();

        _ = provider.GetRequiredService<IMauiPresentationState>();
        IAppNavRuntime runtime = provider.GetRequiredService<IAppNavRuntime>();

        await provider.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => runtime
            .NavigateAsync(RouterNavigationRequest.FromRoute(
                new TestRoute("disposed"), NavigationRequestSource.Test))
            .AsTask());
    }

    [Fact]
    public async Task AddAppNavPagesComposesContributorMappingsWithInlineMappings()
    {
        var services = new ServiceCollection();
        services.AddAppNavPages(pages => pages.MapPage<ContributorRoute>((_, _) => new ContributorPage()));
        services.AddAppNav<ThrowingPlanner>(
            Routes(),
            pages => pages.MapPage<InlineRoute>((_, _) => new InlinePage()));

        using var provider = services.BuildServiceProvider();
        // The router binds the lease registry the page factory opens entry leases from; pages for entries without a
        // lease are built only while the router is presenting, as the presenter would build them.
        _ = provider.GetRequiredService<IAppNavRuntime>();
        provider.GetRequiredService<RouteEntryLeaseRegistry>().BeginPresentation();
        var pageFactory = provider.GetRequiredService<IMauiRoutePageFactory>();

        Assert.IsType<InlinePage>(await pageFactory.CreatePageAsync(new RouteEntry("inline", new InlineRoute("inline"))));
        Assert.IsType<ContributorPage>(await pageFactory.CreatePageAsync(new RouteEntry("contributor", new ContributorRoute("contributor"))));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AddAppNavPagesRejectsCollisionWithInlineMapping(bool contributorFirst)
    {
        var services = new ServiceCollection();
        if (contributorFirst)
            services.AddAppNavPages(pages => pages.MapPageFromServices<InlineRoute, ContributorPage>());

        services.AddAppNav<ThrowingPlanner>(
            Routes(),
            pages => pages.MapPage<InlineRoute>((_, _) => new InlinePage()));

        if (!contributorFirst)
            services.AddAppNavPages(pages => pages.MapPageFromServices<InlineRoute, ContributorPage>());

        using var provider = services.BuildServiceProvider();
        var exception = Assert.Throws<InvalidOperationException>(() =>
            provider.GetRequiredService<IMauiRoutePageFactory>());

        Assert.Contains(typeof(InlineRoute).FullName!, exception.Message);
    }

    [Fact]
    public void AddAppNavStartupExposesPublicExternalIngressSeam()
    {
        var services = new ServiceCollection();
        services.AddAppNav<ThrowingPlanner>(
            Routes(),
            pages => pages.MapPage<TestRoute>((_, _) => new TestPage()));
        services.AddAppNavStartup();

        using var provider = services.BuildServiceProvider();

        Assert.NotNull(provider.GetRequiredService<IMauiExternalNavigationDispatcher>());
        Assert.NotNull(provider.GetRequiredService<IAppNavStartupService>());
    }

    [Fact]
    public void AddAppNavFileDeferredNavigationRequestsRequiresNonNullConfiguration()
    {
        System.Reflection.MethodInfo method = typeof(AppNavServiceCollectionExtensions)
            .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Single(candidate => candidate.Name == nameof(
                AppNavServiceCollectionExtensions.AddAppNavFileDeferredNavigationRequests));
        System.Reflection.ParameterInfo configure = method.GetParameters()[1];

        Assert.False(configure.IsOptional);
        Assert.False(configure.HasDefaultValue);
        Assert.Equal(
            System.Reflection.NullabilityState.NotNull,
            new System.Reflection.NullabilityInfoContext().Create(configure).ReadState);

        var exception = Assert.Throws<ArgumentNullException>(() =>
            new ServiceCollection().AddAppNavFileDeferredNavigationRequests(null!));

        Assert.Equal("configure", exception.ParamName);
    }

    [Fact]
    public void AddAppNavFileDeferredNavigationRequestsValidatesConfigurationImmediately()
    {
        var missingBaseUri = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddAppNavFileDeferredNavigationRequests(_ => { }));
        Assert.Contains("BaseUri must be configured explicitly", missingBaseUri.Message, StringComparison.Ordinal);

        Assert.Equal(
            "value",
            Assert.Throws<ArgumentException>(() =>
                new ServiceCollection().AddAppNavFileDeferredNavigationRequests(options =>
                    options.BaseUri = new Uri("/relative", UriKind.Relative))).ParamName);
        Assert.Equal(
            "Path",
            AssertInvalidFileStoreRegistration<ArgumentException>(options => options.Path = " ").ParamName);
        Assert.Equal(
            "MaximumPendingRequests",
            AssertInvalidFileStoreRegistration<ArgumentOutOfRangeException>(
                options => options.MaximumPendingRequests = 0).ParamName);
        Assert.Equal(
            "MaximumFileSize",
            AssertInvalidFileStoreRegistration<ArgumentOutOfRangeException>(
                options => options.MaximumFileSize = 0).ParamName);
        Assert.Equal(
            "MaximumRequestAge",
            AssertInvalidFileStoreRegistration<ArgumentOutOfRangeException>(
                options => options.MaximumRequestAge = TimeSpan.Zero).ParamName);
    }

    [Fact]
    public void AddAppNavFileDeferredNavigationRequestsRegistersStoreAndReplayer()
    {
        var services = new ServiceCollection();
        var path = Path.Combine(Path.GetTempPath(), $"appnav-deferred-{Guid.NewGuid():N}.json");
        MauiFileDeferredNavigationRequestStoreOptions? configuredOptions = null;
        var configureCalls = 0;
        services.AddAppNav<ThrowingPlanner>(
            Routes(),
            pages => pages.MapPage<TestRoute>((_, _) => new TestPage()));
        services.AddAppNavFileDeferredNavigationRequests(options =>
        {
            configureCalls++;
            options.Path = path;
            options.BaseUri = new Uri("https://example.com/");
            configuredOptions = options;
        });
        Assert.Equal(1, configureCalls);

        using var provider = services.BuildServiceProvider();

        Assert.Same(configuredOptions, provider.GetRequiredService<MauiFileDeferredNavigationRequestStoreOptions>());
        Assert.NotNull(provider.GetRequiredService<IDeferredNavigationRequestStore>());
        Assert.NotNull(provider.GetRequiredService<IDeferredNavigationRequestReplayer>());
        Assert.Equal(1, configureCalls);
    }

    [Theory]
    [InlineData(NavigationDiagnosticDataMode.Safe)]
    [InlineData(NavigationDiagnosticDataMode.Full)]
    public async Task AddAppNavFileDeferredNavigationRequestsUsesConfiguredReplayDiagnostics(
        NavigationDiagnosticDataMode mode)
    {
        var services = new ServiceCollection();
        var store = new InMemoryDeferredNavigationRequestStore();
        services.AddSingleton<IDeferredNavigationRequestStore>(store);
        services.AddSingleton<IRouterNavigator>(new RecordingRouterNavigator());
        services.AddAppNavFileDeferredNavigationRequests(options =>
        {
            options.Path = Path.Combine(Path.GetTempPath(), $"appnav-deferred-{Guid.NewGuid():N}.json");
            options.BaseUri = new Uri("https://example.com/");
        });
        services.AddAppNavDiagnostics(options => options.DataMode = mode);
        using ServiceProvider provider = services.BuildServiceProvider();
        NavigationDiagnosticEvent? observed = null;
        provider.GetRequiredService<NavigationDiagnostics>().EventWritten +=
            (_, diagnosticEvent) => observed = diagnosticEvent;
        await store.EnqueueAsync(RouterNavigationRequest.FromRoute(
            new TestRoute("private-route-value"), NavigationRequestSource.AppLink));

        var replayer = provider.GetRequiredService<IDeferredNavigationRequestReplayer>();
        Assert.Equal(new DeferredNavigationReplayResult(1, 0, 1), await replayer.ReplayAsync());

        Assert.NotNull(observed);
        Assert.Equal(NavigationDiagnosticEventKind.DeferredRequestReplayFailed, observed.Kind);
        Assert.Equal(typeof(TestRoute).FullName, observed.Data[NavigationDiagnosticDataKeys.RouteType]);
        Assert.Equal(
            mode == NavigationDiagnosticDataMode.Full,
            observed.Data.ContainsKey(NavigationDiagnosticDataKeys.ExceptionMessage));
    }

    private static TException AssertInvalidFileStoreRegistration<TException>(
        Action<MauiFileDeferredNavigationRequestStoreOptions> makeInvalid)
        where TException : Exception
    {
        return Assert.Throws<TException>(() =>
            new ServiceCollection().AddAppNavFileDeferredNavigationRequests(options =>
            {
                options.BaseUri = new Uri("https://example.com/");
                makeInvalid(options);
            }));
    }

    private static RouteTable Routes()
    {
        return RouteTable.Create(routes =>
        {
            routes.MapRoute<TestRoute>("/tests/{id}");
            routes.MapRoute<InlineRoute>("/inline/{id}");
            routes.MapRoute<ContributorRoute>("/contributors/{id}");
        });
    }

    private sealed record TestRoute(string Id) : AppRoute;

    private sealed record InlineRoute(string Id) : AppRoute;

    private sealed record ContributorRoute(string Id) : AppRoute;

    private sealed class TestPage : ContentPage;

    private sealed class SuppressingPresentationPolicy : IMauiPresentationOperationPolicy
    {
        public MauiPresentationOperationOptions Resolve(MauiPresentationOperationContext context) =>
            new() { Motion = MauiPresentationMotion.Suppressed };
    }

    private sealed class TestBranchHostFactory(
        MauiBranchHostPlacement supportedPlacements = MauiBranchHostPlacement.Nested) : IMauiBranchHostFactory
    {
        public MauiBranchHostPlacement SupportedPlacements => supportedPlacements;

        public ValueTask<IMauiBranchHost> CreateAsync(
            MauiBranchHostCreationContext context,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class AsyncDisposePage(AsyncDisposeMarker marker) : ContentPage
    {
        public AsyncDisposeMarker Marker { get; } = marker;
    }

    private sealed class InlinePage : ContentPage;

    private sealed class ContributorPage : ContentPage;

    private sealed class ThrowingPlanner : IAppNavigationPlanner
    {
        public ValueTask<NavigationPlan> CreatePlanAsync(
            NavigationPlanningContext context,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException("Registration tests do not execute navigation.");
        }
    }

    private sealed class RecordingPlanner : IAppNavigationPlanner
    {
        public ValueTask<NavigationPlan> CreatePlanAsync(
            NavigationPlanningContext context,
            CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(new NavigationPlan(NavigationState.Empty));
        }
    }

    private sealed class CapturingPlanner : IAppNavigationPlanner
    {
        public AppRoute? LastRoute { get; private set; }

        public ValueTask<NavigationPlan> CreatePlanAsync(
            NavigationPlanningContext context,
            CancellationToken cancellationToken = default)
        {
            LastRoute = context.Route;
            return ValueTask.FromResult(new NavigationPlan(NavigationState.Empty));
        }
    }

    private sealed class PagePlanner : IAppNavigationPlanner
    {
        public ValueTask<NavigationPlan> CreatePlanAsync(
            NavigationPlanningContext context,
            CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(new NavigationPlan(new NavigationState(
                [
                    new WindowNode(
                        "main",
                        new StackNode("main-stack", [new RouteEntry("page", context.Route)]))
                ],
                "main")));
        }
    }

    private sealed class AsyncDisposeMarker : IAsyncDisposable
    {
        public int DisposeCount { get; private set; }

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ReentrantDisposalPolicy : INavigationRequestPolicy
    {
        public IRouterNavigator? NavigatorToDispose { get; set; }

        public async ValueTask<RouterNavigationRequest> ApplyAsync(
            NavigationRequestPolicyContext context,
            CancellationToken cancellationToken = default)
        {
            if (NavigatorToDispose is { } navigator)
                await navigator.DisposeAsync();

            return context.Request;
        }
    }

    private sealed class RecordingRequestPolicy : INavigationRequestPolicy
    {
        public const string ExceptionMessage = "Request policy invoked.";

        public int ApplyCount { get; private set; }

        public ValueTask<RouterNavigationRequest> ApplyAsync(
            NavigationRequestPolicyContext context,
            CancellationToken cancellationToken = default)
        {
            ApplyCount++;
            throw new InvalidOperationException(ExceptionMessage);
        }
    }

    private sealed class RedirectingPolicy : INavigationRequestPolicy
    {
        public int ApplyCount { get; private set; }

        public ValueTask<RouterNavigationRequest> ApplyAsync(
            NavigationRequestPolicyContext context,
            CancellationToken cancellationToken = default)
        {
            ApplyCount++;
            return ValueTask.FromResult(context.Request.WithTarget(new TestRoute("redirected")));
        }
    }

    private sealed class RecordingRequestTransformer : INavigationRequestTransformer
    {
        public int TransformCount { get; private set; }

        public ValueTask<RouterNavigationRequest> TransformAsync(
            NavigationRequestTransformContext context,
            CancellationToken cancellationToken = default)
        {
            TransformCount++;
            return ValueTask.FromResult(context.Request);
        }
    }

    private sealed class RecordingBackNavigator : IBackNavigator
    {
        public int CreateCount { get; private set; }

        public NavigationPlan? CreateBackPlan(BackNavigationContext context)
        {
            CreateCount++;
            return null;
        }
    }

    private sealed class RecordingBackPolicy(string name, List<string> calls) : IBackNavigationPolicy
    {
        public ValueTask<BackNavigationPolicyDecision> EvaluateAsync(
            BackNavigationPolicyContext context,
            CancellationToken cancellationToken = default)
        {
            calls.Add(name);
            return ValueTask.FromResult(BackNavigationPolicyDecision.Continue);
        }
    }

    private sealed class FixedBackNavigator : IBackNavigator
    {
        public NavigationPlan CreateBackPlan(BackNavigationContext context) =>
            new(NavigationState.Empty, NavigationPlanKind.Back);
    }

    private sealed class RecordingRouterNavigator : IRouterNavigator
    {
        public NavigationState CurrentState => NavigationState.Empty;

        public NavigationHistory History => NavigationHistory.Empty;

        public ValueTask<NavigationResult> NavigateAsync(RouterNavigationRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<BackNavigationResult> BackAsync(BackNavigationRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask RefreshPresentationAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<NavigationResult> ReconcileAsync(NavigationReconciliation reconciliation, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
