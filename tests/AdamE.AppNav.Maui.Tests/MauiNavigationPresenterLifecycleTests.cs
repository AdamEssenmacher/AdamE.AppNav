using System.Reflection;
using AdamE.AppNav.Diagnostics;
using AdamE.AppNav.Maui;
using AdamE.AppNav.Maui.DependencyInjection;
using AdamE.AppNav.Navigation;
using AdamE.AppNav.Plans;
using AdamE.AppNav.Policies;
using AdamE.AppNav.Presentation;
using AdamE.AppNav.Requests;
using AdamE.AppNav.Routing;
using AdamE.AppNav.State;
using DeviceRunners.UITesting.Xunit3;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Controls;

namespace AdamE.AppNav.Maui.Tests;

public sealed class MauiNavigationPresenterLifecycleTests
{
    [UIFact]
    public async Task DestroyedWindowSuspendsNativePresentationAndBuildsOnlyLatestLogicalState()
    {
        var fixture = new PresenterFixture();
        NavigationPlan initialPlan = Plan(Stack("schools", Entry("schools")));
        await fixture.Presenter.ApplyAsync(
            initialPlan,
            Context(new TestPageRoute("schools")));
        await fixture.Presenter.PushAsync<TestPresentationPage>("transient");
        var destroyedRoot = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        var destroyedWindow = new Window();
        await fixture.Presenter.AttachWindowAsync(destroyedWindow);
        var rootChanges = new List<Page?>();
        fixture.Presenter.RootPageChanged += (_, page) => rootChanges.Add(page);

        ((Microsoft.Maui.IWindow)destroyedWindow).Created();
        ((Microsoft.Maui.IWindow)destroyedWindow).Destroying();

        Assert.Null(fixture.Presenter.AttachedWindow);
        Assert.Null(fixture.Presenter.CurrentPage);
        Assert.Same(destroyedRoot, destroyedWindow.Page);
        Assert.Null(Assert.Single(rootChanges));
        Assert.Empty(fixture.Factory.ReleasedPages);
        Assert.Empty(fixture.Factory.ReleasedPresentationPages);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Presenter.AttachWindowAsync(destroyedWindow).AsTask());

        int pagesBeforeHostlessNavigation = fixture.Factory.CreatedPages.Count;
        NavigationPlan intermediate = Plan(Stack("schools", Entry("schools"), Entry("details")));
        await fixture.Presenter.ApplyAsync(
            intermediate,
            Context(new TestPageRoute("details"), initialPlan.TargetState));
        NavigationPlan latest = Plan(Stack(
            "schools",
            Entry("schools"),
            Entry("details"),
            Entry("settings")));
        await fixture.Presenter.ApplyAsync(
            latest,
            Context(new TestPageRoute("settings"), intermediate.TargetState));
        Assert.Equal(pagesBeforeHostlessNavigation, fixture.Factory.CreatedPages.Count);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Presenter.PushAsync<TestPresentationPage>("hostless").AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Presenter.PopAsync().AsTask());

        var replacementWindow = new Window();
        await fixture.Presenter.AttachWindowAsync(replacementWindow);

        var replacementRoot = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        Assert.NotSame(destroyedRoot, replacementRoot);
        Assert.Same(replacementRoot, replacementWindow.Page);
        Assert.Equal(
            ["schools", "details", "settings"],
            replacementRoot.Navigation.NavigationStack.Select(page => page.Title));
        Assert.Single(fixture.Factory.CreatedPresentationPages);
        await fixture.Presenter.StartShutdown();
    }

    [UIFact]
    public async Task RecreatedWindowCanBeAttachedAfterItsNextCreatedEvent()
    {
        var fixture = new PresenterFixture();
        var window = new Window();
        var lifecycle = (Microsoft.Maui.IWindow)window;
        await fixture.Presenter.AttachWindowAsync(window);
        await fixture.Presenter.ApplyAsync(
            Plan(Stack("schools", Entry("schools"))),
            Context(new TestPageRoute("schools")));
        var oldRoot = window.Page;

        lifecycle.Created();
        lifecycle.Destroying();
        lifecycle.Created();
        lifecycle.Destroying();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Presenter.AttachWindowAsync(window).AsTask());

        lifecycle.Created();
        await fixture.Presenter.AttachWindowAsync(window);

        Assert.Same(window, fixture.Presenter.AttachedWindow);
        Assert.IsType<NavigationPage>(window.Page);
        Assert.NotSame(oldRoot, window.Page);
        Assert.Same(window.Page, fixture.Presenter.CurrentPage);
        await fixture.Presenter.StartShutdown();
    }

    [UIFact]
    public async Task RecreatedWindowDestroyedAfterFailedRebuildWaitsForNextCreatedEvent()
    {
        var verifier = new TogglePresentationVerifier();
        var fixture = new PresenterFixture(presentationVerifier: verifier);
        var window = new Window();
        var lifecycle = (Microsoft.Maui.IWindow)window;
        await fixture.Presenter.AttachWindowAsync(window);
        await fixture.Presenter.ApplyAsync(
            Plan(Stack("schools", Entry("schools"))),
            Context(new TestPageRoute("schools")));
        Page? firstRoot = window.Page;

        lifecycle.Created();
        lifecycle.Destroying();
        lifecycle.Created();

        verifier.Fail = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Presenter.AttachWindowAsync(window).AsTask());
        Assert.Null(fixture.Presenter.AttachedWindow);
        Assert.False(fixture.Presenter.ObserveWindowAndCheckForRecreation(window));

        lifecycle.Destroying();
        verifier.Fail = false;
        Assert.True(fixture.Presenter.ObserveWindowAndCheckForRecreation(window));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Presenter.AttachWindowAsync(window).AsTask());
        Assert.Null(fixture.Presenter.CurrentPage);

        lifecycle.Created();
        await fixture.Presenter.AttachWindowAsync(window);

        Assert.Same(window, fixture.Presenter.AttachedWindow);
        Assert.IsType<NavigationPage>(window.Page);
        Assert.NotSame(firstRoot, window.Page);
        Assert.Same(window.Page, fixture.Presenter.CurrentPage);
        await fixture.Presenter.StartShutdown();
    }

    [UIFact]
    public async Task DetachedWindowDestroyedBeforeReattachmentWaitsForNextCreatedEvent()
    {
        var fixture = new PresenterFixture();
        var window = new Window();
        var lifecycle = (Microsoft.Maui.IWindow)window;
        await fixture.Presenter.ApplyAsync(
            Plan(Stack("schools", Entry("schools"))),
            Context(new TestPageRoute("schools")));
        Page? root = fixture.Presenter.CurrentPage;

        await fixture.Presenter.AttachWindowAsync(window);
        lifecycle.Created();
        await fixture.Presenter.DetachWindowAsync(window);
        lifecycle.Destroying();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Presenter.AttachWindowAsync(window).AsTask());
        Assert.Same(root, fixture.Presenter.CurrentPage);

        lifecycle.Created();
        await fixture.Presenter.AttachWindowAsync(window);

        Assert.Same(window, fixture.Presenter.AttachedWindow);
        Assert.Same(root, window.Page);
        await fixture.Presenter.StartShutdown();
    }

    [UIFact]
    public async Task FailedReplacementPublishesNoPartialTreeAndRemainsRetryable()
    {
        var verifier = new TogglePresentationVerifier();
        var fixture = new PresenterFixture(presentationVerifier: verifier);
        await fixture.Presenter.ApplyAsync(
            Plan(Stack("schools", Entry("schools"))),
            Context(new TestPageRoute("schools")));
        var destroyedWindow = new Window();
        await fixture.Presenter.AttachWindowAsync(destroyedWindow);
        ((Microsoft.Maui.IWindow)destroyedWindow).Created();
        ((Microsoft.Maui.IWindow)destroyedWindow).Destroying();

        verifier.Fail = true;
        var rejectedWindow = new Window();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Presenter.AttachWindowAsync(rejectedWindow).AsTask());
        Assert.Null(fixture.Presenter.CurrentPage);
        Assert.Null(fixture.Presenter.AttachedWindow);
        Assert.Null(rejectedWindow.Page);

        verifier.Fail = false;
        var replacementWindow = new Window();
        await fixture.Presenter.AttachWindowAsync(replacementWindow);
        Assert.Same(fixture.Presenter.CurrentPage, replacementWindow.Page);
        await fixture.Presenter.StartShutdown();
    }

    [UIFact]
    public async Task DeferredModalCallbackFromDestroyedEpochCannotChangeReplacementState()
    {
        var dispatcher = new ControlledMainThreadDispatcher();
        var fixture = new PresenterFixture(
            mainThreadDispatcher: dispatcher);
        var state = new NavigationState(
            [new WindowNode(
                "main",
                Stack("schools", Entry("schools")),
                [new ModalNode("cart", Entry("cart"))])],
            "main");
        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(state),
            Context(new TestPageRoute("cart")));
        var root = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        Page modal = Assert.Single(root.Navigation.ModalStack);
        var reconciliations = new List<NavigationReconciliation>();
        fixture.Presenter.ReconciliationRequested += (_, args) => reconciliations.Add(args.Reconciliation);
        var destroyedWindow = new Window();
        await fixture.Presenter.AttachWindowAsync(destroyedWindow);

        fixture.Presenter.ScheduleModalDismissalReconciliation(modal);
        Assert.Equal(1, dispatcher.PendingCallbacks);
        ((Microsoft.Maui.IWindow)destroyedWindow).Created();
        ((Microsoft.Maui.IWindow)destroyedWindow).Destroying();
        var replacementWindow = new Window();
        await fixture.Presenter.AttachWindowAsync(replacementWindow);
        dispatcher.RunPendingCallbacks();
        Assert.Empty(reconciliations);
        Assert.Single(Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage).Navigation.ModalStack);
        await fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task DisposeReleasesCurrentStackPagesAndDetachesHandlersOnce()
    {
        var fixture = new PresenterFixture();

        await fixture.Presenter.ApplyAsync(
            Plan(Stack("schools", Entry("schools"), Entry("school-riverside"))),
            Context(new TestPageRoute("school-riverside")));

        var routePages = fixture.Factory.CreatedPages.ToArray();
        Assert.Equal(2, routePages.Length);

        _ = fixture.Presenter.StartShutdown();
        _ = fixture.Presenter.StartShutdown();
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            fixture.Presenter.AttachWindowAsync(new Window()).AsTask());
        await fixture.Presenter.StartShutdown();

        Assert.All(routePages, page => Assert.Equal(1, fixture.Factory.ReleaseCountFor(page)));
        Assert.Equal(2, fixture.Factory.ReleasedPages.Count);
        Assert.Null(fixture.Presenter.CurrentPage);
        Assert.Contains(fixture.Observer.Events, diagnosticEvent =>
            diagnosticEvent.Kind == NavigationDiagnosticEventKind.PresentationHandlerDetached &&
            diagnosticEvent.Data[NavigationDiagnosticDataKeys.HandlerName]?.ToString() == "NavigationPage.Popped/PoppedToRoot");
        Assert.Contains(fixture.Observer.Events, diagnosticEvent =>
            diagnosticEvent.Kind == NavigationDiagnosticEventKind.PresentationPresenterDisposed);
    }

    [Fact]
    public async Task DetachWindowKeepsCurrentPageAlive()
    {
        var fixture = new PresenterFixture();

        await fixture.Presenter.ApplyAsync(
            Plan(Stack("schools", Entry("schools"))),
            Context(new TestPageRoute("schools")));

        var currentPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        var window = new Window();
        var replacementWindow = new Window();

        await fixture.Presenter.AttachWindowAsync(window);
        Assert.Same(currentPage, window.Page);

        await fixture.Presenter.DetachWindowAsync(window);

        Assert.Null(window.Page);
        Assert.Same(currentPage, fixture.Presenter.CurrentPage);
        Assert.Empty(fixture.Factory.ReleasedPages);

        await fixture.Presenter.AttachWindowAsync(replacementWindow);

        Assert.Same(currentPage, replacementWindow.Page);
        Assert.Same(replacementWindow, fixture.Presenter.AttachedWindow);
        Assert.Empty(fixture.Factory.ReleasedPages);

        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task FailedNormalReleaseRemainsOwnedByItsEpoch()
    {
        var factory = new ThrowingReleaseRoutePageFactory();
        var presenter = new MauiNavigationPresenter(factory);
        await presenter.ApplyAsync(
            Plan(Stack("schools", Entry("schools"))),
            Context(new TestPageRoute("schools")));
        var root = Assert.IsType<NavigationPage>(presenter.CurrentPage);
        Page routePage = Assert.Single(root.Navigation.NavigationStack);
        MethodInfo detach = typeof(MauiNavigationPresenter).GetMethod(
            "DetachPageTreeWithFailuresAsync",
            BindingFlags.Instance | BindingFlags.NonPublic) ??
            throw new InvalidOperationException("DetachPageTreeWithFailuresAsync was not found.");

        ValueTask release = Assert.IsType<ValueTask>(detach.Invoke(presenter, [routePage]));
        await Assert.ThrowsAsync<AggregateException>(() => release.AsTask());

        Assert.True(NativeTreeEpoch(presenter).Owns(routePage));
        await presenter.StartShutdown();
    }

    [Fact]
    public async Task AttachWindowReplacementTransfersCurrentPageAndLifecycleHandlers()
    {
        var fixture = new PresenterFixture();
        await fixture.Presenter.ApplyAsync(
            Plan(Stack("schools", Entry("schools"))),
            Context(new TestPageRoute("schools")));

        Page currentPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        var originalWindow = new Window();
        var replacementWindow = new Window();
        var originalHandlerCounts = WindowLifecycleEventNames.ToDictionary(
            eventName => eventName,
            eventName => EventHandlerCount(originalWindow, eventName),
            StringComparer.Ordinal);
        var replacementHandlerCounts = WindowLifecycleEventNames.ToDictionary(
            eventName => eventName,
            eventName => EventHandlerCount(replacementWindow, eventName),
            StringComparer.Ordinal);

        await fixture.Presenter.AttachWindowAsync(originalWindow);
        await fixture.Presenter.AttachWindowAsync(replacementWindow);

        Assert.Null(originalWindow.Page);
        Assert.Same(currentPage, replacementWindow.Page);
        Assert.Same(currentPage, fixture.Presenter.CurrentPage);
        Assert.Same(replacementWindow, fixture.Presenter.AttachedWindow);
        Assert.Equal("main", fixture.Presenter.AttachedWindowId);
        Assert.Empty(fixture.Factory.ReleasedPages);
        foreach (string eventName in WindowLifecycleEventNames)
        {
            int lifetimeHandler = eventName is nameof(Window.Created) or nameof(Window.Destroying) ? 1 : 0;
            int attachmentHandler = eventName == nameof(Window.Created) ? 0 : 1;
            Assert.Equal(originalHandlerCounts[eventName] + lifetimeHandler, EventHandlerCount(originalWindow, eventName));
            Assert.Equal(replacementHandlerCounts[eventName] + lifetimeHandler + attachmentHandler,
                EventHandlerCount(replacementWindow, eventName));
        }

        await fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task AttachWindowReplacementDoesNotClearPageNotOwnedByPresenter()
    {
        var fixture = new PresenterFixture();
        await fixture.Presenter.ApplyAsync(
            Plan(Stack("schools", Entry("schools"))),
            Context(new TestPageRoute("schools")));

        Page currentPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        var originalWindow = new Window();
        await fixture.Presenter.AttachWindowAsync(originalWindow);
        var hostOwnedPage = new ContentPage();
        originalWindow.Page = hostOwnedPage;
        var replacementWindow = new Window();

        await fixture.Presenter.AttachWindowAsync(replacementWindow);

        Assert.Same(hostOwnedPage, originalWindow.Page);
        Assert.Same(currentPage, replacementWindow.Page);
        Assert.Same(currentPage, fixture.Presenter.CurrentPage);

        await fixture.Presenter.StartShutdown();
    }

    [UIFact]
    public async Task CancelledAttachmentQueuedForMainThreadDoesNotMutateWindowOwnership()
    {
        Assert.True(MainThread.IsMainThread);
        var fixture = new PresenterFixture();
        var originalPlaceholder = new ContentPage { Title = "original-placeholder" };
        var replacementPlaceholder = new ContentPage { Title = "replacement-placeholder" };
        var originalWindow = new Window(originalPlaceholder);
        var replacementWindow = new Window(replacementPlaceholder);
        await fixture.Presenter.AttachWindowAsync(originalWindow);
        using var cancellation = new CancellationTokenSource();
        SemaphoreSlim operationLock = PresentationOperationLock(fixture.Presenter);

        Task attachment = Task.Run(() => fixture.Presenter
            .AttachWindowAsync(replacementWindow, cancellationToken: cancellation.Token)
            .AsTask());
        Assert.True(SpinWait.SpinUntil(
            () => operationLock.CurrentCount == 0,
            TimeSpan.FromSeconds(5)));

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => attachment);
        Assert.Same(originalWindow, fixture.Presenter.AttachedWindow);
        Assert.Same(originalPlaceholder, originalWindow.Page);
        Assert.Same(replacementPlaceholder, replacementWindow.Page);
        await fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task PresentationStateTracksRootPageAndAttachedWindow()
    {
        var fixture = new PresenterFixture();
        IMauiPresentationState presentationState = fixture.Presenter;

        Assert.Null(presentationState.RootPage);
        Assert.Null(presentationState.AttachedWindow);
        Assert.Null(presentationState.AttachedWindowId);

        await fixture.Presenter.ApplyAsync(
            Plan(Stack("schools", Entry("schools"))),
            Context(new TestPageRoute("schools")));

        var rootPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        var window = new Window();

        await fixture.Presenter.AttachWindowAsync(window, "main");

        Assert.Same(rootPage, presentationState.RootPage);
        Assert.Same(rootPage, fixture.Presenter.CurrentPage);
        Assert.Same(window, presentationState.AttachedWindow);
        Assert.Equal("main", presentationState.AttachedWindowId);

        await fixture.Presenter.DetachWindowAsync(window);

        Assert.Same(rootPage, presentationState.RootPage);
        Assert.Null(presentationState.AttachedWindow);
        Assert.Null(presentationState.AttachedWindowId);

        _ = fixture.Presenter.StartShutdown();
        await fixture.Presenter.StartShutdown();

        Assert.Null(presentationState.RootPage);
        Assert.Null(presentationState.AttachedWindow);
        Assert.Null(presentationState.AttachedWindowId);
    }

    [Fact]
    public async Task AttachWindowSameWindowDoesNotDuplicateLifecycleHandlers()
    {
        var fixture = new PresenterFixture();
        var window = new Window();
        var initialHandlerCounts = WindowLifecycleEventNames.ToDictionary(
            eventName => eventName,
            eventName => EventHandlerCount(window, eventName),
            StringComparer.Ordinal);

        await fixture.Presenter.AttachWindowAsync(window);
        await fixture.Presenter.AttachWindowAsync(window);

        foreach (var eventName in WindowLifecycleEventNames)
        {
            int handlersAdded = eventName == nameof(Window.Destroying) ? 2 : 1;
            Assert.Equal(initialHandlerCounts[eventName] + handlersAdded, EventHandlerCount(window, eventName));
        }

        await fixture.Presenter.DetachWindowAsync(window);

        foreach (var eventName in WindowLifecycleEventNames)
        {
            int lifetimeHandler = eventName is nameof(Window.Created) or nameof(Window.Destroying) ? 1 : 0;
            Assert.Equal(initialHandlerCounts[eventName] + lifetimeHandler, EventHandlerCount(window, eventName));
        }

        _ = fixture.Presenter.StartShutdown();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task AttachWindowRejectsMissingWindowId(string? windowId)
    {
        var fixture = new PresenterFixture();

        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            fixture.Presenter.AttachWindowAsync(new Window(), windowId!).AsTask());

        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task AttachWindowRejectsPresentedWindowMismatchBeforeMutatingEitherAttachment()
    {
        var fixture = new PresenterFixture();
        var originalWindow = new Window();
        await fixture.Presenter.AttachWindowAsync(originalWindow, "main");
        int originalActivatedHandlers = EventHandlerCount(originalWindow, "Activated");

        await fixture.Presenter.ApplyAsync(
            Plan(Stack("schools", Entry("schools"))),
            Context(new TestPageRoute("schools")));
        Page currentPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        var replacementWindow = new Window();
        int replacementActivatedHandlers = EventHandlerCount(replacementWindow, "Activated");

        var exception = await Assert.ThrowsAsync<AppNavigationConfigurationException>(() =>
            fixture.Presenter.AttachWindowAsync(replacementWindow, "secondary").AsTask());

        Assert.Contains("does not match", exception.Message, StringComparison.Ordinal);
        Assert.Same(originalWindow, fixture.Presenter.AttachedWindow);
        Assert.Equal("main", fixture.Presenter.AttachedWindowId);
        Assert.Same(currentPage, originalWindow.Page);
        Assert.Null(replacementWindow.Page);
        Assert.Equal(originalActivatedHandlers, EventHandlerCount(originalWindow, "Activated"));
        Assert.Equal(replacementActivatedHandlers, EventHandlerCount(replacementWindow, "Activated"));

        _ = fixture.Presenter.StartShutdown();
        await fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task AttachWindowRejectsMissingIdWithoutDetachingExistingWindow()
    {
        var fixture = new PresenterFixture();
        var originalWindow = new Window();
        await fixture.Presenter.AttachWindowAsync(originalWindow, "main");
        int originalActivatedHandlers = EventHandlerCount(originalWindow, "Activated");

        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            fixture.Presenter.AttachWindowAsync(new Window(), " ").AsTask());

        Assert.Same(originalWindow, fixture.Presenter.AttachedWindow);
        Assert.Equal(originalActivatedHandlers, EventHandlerCount(originalWindow, "Activated"));
        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task AttachedWindowMismatchIsRejectedBeforeNativeMutation()
    {
        var fixture = new PresenterFixture();
        var window = new Window();
        await fixture.Presenter.AttachWindowAsync(window, "main");

        var exception = await Assert.ThrowsAsync<AppNavigationConfigurationException>(() => fixture.Presenter
            .ApplyAsync(
                Plan(new WindowNode("secondary", Stack("stack", Entry("detail")))),
                Context(new TestPageRoute("detail")))
            .AsTask());

        Assert.Contains("does not match", exception.Message, StringComparison.Ordinal);
        Assert.Null(window.Page);
        Assert.Null(fixture.Presenter.CurrentPage);
        Assert.Empty(fixture.Factory.CreatedPages);
    }

    [Fact]
    public async Task AttachedWindowRejectsWindowlessPlanBeforeNativeMutation()
    {
        var fixture = new PresenterFixture();
        var window = new Window();
        await fixture.Presenter.AttachWindowAsync(window, "main");

        var exception = await Assert.ThrowsAsync<AppNavigationConfigurationException>(() => fixture.Presenter
            .ApplyAsync(
                new NavigationPlan(NavigationState.Empty),
                Context(new TestPageRoute("empty")))
            .AsTask());

        Assert.Contains("must contain", exception.Message, StringComparison.Ordinal);
        Assert.Null(window.Page);
        Assert.Null(fixture.Presenter.CurrentPage);
        Assert.Empty(fixture.Factory.CreatedPages);
    }

    [Fact]
    public async Task MultiWindowPlanIsRejectedBeforeNativeMutation()
    {
        var fixture = new PresenterFixture();
        var state = new NavigationState(
            [
                new WindowNode("main", Stack("main-stack", Entry("main"))),
                new WindowNode("secondary", Stack("secondary-stack", Entry("secondary")))
            ],
            "main");

        await Assert.ThrowsAsync<NotSupportedException>(() => fixture.Presenter
            .ApplyAsync(
                new NavigationPlan(state),
                Context(new TestPageRoute("main")))
            .AsTask());

        Assert.Null(fixture.Presenter.CurrentPage);
        Assert.Empty(fixture.Factory.CreatedPages);
    }

    [Fact]
    public async Task EmptyStateClearsCurrentPageAndReleasesPreviousTree()
    {
        var fixture = new PresenterFixture();

        await fixture.Presenter.ApplyAsync(
            Plan(Stack("schools", Entry("schools"), Entry("school-riverside"))),
            Context(new TestPageRoute("school-riverside")));

        var routePages = fixture.Factory.CreatedPages.ToArray();

        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(NavigationState.Empty),
            Context(new TestPageRoute("empty"), fixture.PresenterState));

        Assert.Null(fixture.Presenter.CurrentPage);
        Assert.All(routePages, page => Assert.Equal(1, fixture.Factory.ReleaseCountFor(page)));
    }

    [Fact]
    public async Task GetTopPresentedPageReturnsLeafPageForNavigationStack()
    {
        var fixture = new PresenterFixture();
        IMauiPresentationState presentationState = fixture.Presenter;

        await fixture.Presenter.ApplyAsync(
            Plan(Stack("schools", Entry("schools"), Entry("school-riverside"), Entry("school-middleton"))),
            Context(new TestPageRoute("school-middleton")));

        var navigationPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);

        Assert.Same(navigationPage.CurrentPage, presentationState.GetTopPresentedPage());

        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task GetTopPresentedPageReturnsLeafPageForSelectedBranch()
    {
        var fixture = new PresenterFixture();
        IMauiPresentationState presentationState = fixture.Presenter;

        var branchHost = new BranchHostNode(
            "store-branchHost",
            new[]
            {
                new NavigationBranch("home", "Home", Stack("home-stack", Entry("home"))),
                new NavigationBranch("catalog", "Catalog", Stack("catalog-stack", Entry("catalog")))
            },
            "catalog",
            "catalog");

        await fixture.Presenter.ApplyAsync(
            Plan(branchHost),
            Context(new TestPageRoute("catalog")));

        var tabbedPage = Assert.IsType<TabbedPage>(fixture.Presenter.CurrentPage);
        var selectedBranch = Assert.IsType<NavigationPage>(tabbedPage.CurrentPage);

        Assert.Same(selectedBranch.CurrentPage, presentationState.GetTopPresentedPage());

        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task ConfiguredRootBranchHostUsesFlyoutAndRetainsInactiveBranchTrees()
    {
        var fixture = new PresenterFixture(configurePresentation: options =>
            options.BranchHosts.Add(
                "store-branchHost",
                new MauiBranchHostRegistration(new MauiFlyoutBranchHostFactory("Store", FlyoutLayoutBehavior.Popover, false))));
        BranchHostNode branchHost = StoreBranchHost("catalog");
        var window = new Window(new ContentPage());
        await fixture.Presenter.AttachWindowAsync(window, "main");

        await fixture.Presenter.ApplyAsync(
            Plan(branchHost),
            Context(new TestPageRoute("product")));

        var flyoutPage = Assert.IsType<MauiBranchFlyoutPage>(fixture.Presenter.CurrentPage);
        Assert.Same(flyoutPage, window.Page);
        Assert.Equal("Store", flyoutPage.Flyout.Title);
        Assert.Equal(FlyoutLayoutBehavior.Popover, flyoutPage.FlyoutLayoutBehavior);
        Assert.False(flyoutPage.IsGestureEnabled);
        Assert.Equal(new[] { "home", "catalog" }, flyoutPage.Branches.Select(static branch => branch.Id));
        Page homePage = flyoutPage.Branches[0].Page;
        Page catalogPage = flyoutPage.Branches[1].Page;
        Assert.Same(catalogPage, flyoutPage.Detail);
        Assert.Equal("catalog", flyoutPage.SelectedBranchId);

        flyoutPage.IsPresented = true;
        await fixture.Presenter.ApplyAsync(
            Plan(branchHost with { SelectedBranchId = "home" }),
            Context(new TestPageRoute("home"), fixture.PresenterState));

        Assert.Same(flyoutPage, fixture.Presenter.CurrentPage);
        Assert.Same(homePage, flyoutPage.Detail);
        Assert.Same(catalogPage, flyoutPage.Branches[1].Page);
        Assert.False(flyoutPage.IsPresented);
        Assert.Empty(fixture.Factory.ReleasedPages);
        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task FlyoutMenuSelectionChangesDetailAndRequestsBranchReconciliation()
    {
        var fixture = new PresenterFixture(configurePresentation: options =>
            options.BranchHosts.Add(
                "store-branchHost",
                new MauiBranchHostRegistration(new MauiFlyoutBranchHostFactory("Store", FlyoutLayoutBehavior.Default, true))));
        await fixture.Presenter.ApplyAsync(
            Plan(StoreBranchHost("home")),
            Context(new TestPageRoute("home")));
        var flyoutPage = Assert.IsType<MauiBranchFlyoutPage>(fixture.Presenter.CurrentPage);
        flyoutPage.IsPresented = true;

        NavigationReconciliation reconciliation = await ReconcileAfterNativeMutationAsync(
            fixture.Presenter,
            () =>
            {
                flyoutPage.RequestBranchSelection("catalog");
                return Task.CompletedTask;
            });

        var updated = Assert.IsType<BranchHostNode>(reconciliation.TargetState.ActiveWindow?.Root);
        Assert.Equal("catalog", updated.SelectedBranchId);
        Assert.Equal(NavigationReconciliationSource.BranchChanged, reconciliation.Source);
        Assert.Equal("catalog", flyoutPage.SelectedBranchId);
        Assert.Same(flyoutPage.Branches[1].Page, flyoutPage.Detail);
        Assert.False(flyoutPage.IsPresented);
        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task ConfiguredFlyoutOutsideDirectWindowRootIsRejectedBeforePageCreation()
    {
        var fixture = new PresenterFixture(configurePresentation: options =>
            options.BranchHosts.Add(
                "store-branchHost",
                new MauiBranchHostRegistration(new MauiFlyoutBranchHostFactory("Store", FlyoutLayoutBehavior.Default, true))));
        var nested = new BranchHostNode(
            "outer-tabs",
            new[] { new NavigationBranch("nested", "Nested", StoreBranchHost("home")) },
            "nested");

        NotSupportedException exception = await Assert.ThrowsAsync<NotSupportedException>(() =>
            fixture.Presenter.ApplyAsync(
                Plan(nested),
                Context(new TestPageRoute("home"))).AsTask());

        Assert.Contains("does not support placement 'Nested'", exception.Message, StringComparison.Ordinal);
        Assert.Contains("window root branch 'nested'", exception.Message, StringComparison.Ordinal);
        Assert.Empty(fixture.Factory.CreatedPages);
        Assert.Null(fixture.Presenter.CurrentPage);
        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task SplitIsRejectedBeforePageCreation()
    {
        var fixture = new PresenterFixture();
        var split = new SplitNode(
            "mail",
            Stack("mailboxes", Entry("inbox")),
            Stack("message", Entry("message")),
            SplitColumn.Secondary);
        var tabs = new BranchHostNode(
            "tabs",
            new[] { new NavigationBranch("mail", "Mail", split) },
            "mail");

        NotSupportedException root = await Assert.ThrowsAsync<NotSupportedException>(() =>
            fixture.Presenter.ApplyAsync(Plan(split), Context(new TestPageRoute("message"))).AsTask());
        NotSupportedException nested = await Assert.ThrowsAsync<NotSupportedException>(() =>
            fixture.Presenter.ApplyAsync(Plan(tabs), Context(new TestPageRoute("message"))).AsTask());

        Assert.Contains("does not support split nodes yet; found split 'mail' at window root", root.Message, StringComparison.Ordinal);
        Assert.Contains("at window root branch 'mail'", nested.Message, StringComparison.Ordinal);
        Assert.Empty(fixture.Factory.CreatedPages);
        Assert.Null(fixture.Presenter.CurrentPage);
        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task BranchHostCapabilityFailureOccursBeforeFactoryCreation()
    {
        var factory = new RecordingBranchHostFactory(MauiBranchHostPlacement.Nested);
        var fixture = new PresenterFixture(configurePresentation: options =>
            options.BranchHosts.Add(
                "store-branchHost",
                new MauiBranchHostRegistration(factory)));

        NotSupportedException exception = await Assert.ThrowsAsync<NotSupportedException>(() =>
            fixture.Presenter.ApplyAsync(
                Plan(StoreBranchHost("home")),
                Context(new TestPageRoute("home"))).AsTask());

        Assert.Contains("does not support placement 'WindowRoot'", exception.Message, StringComparison.Ordinal);
        Assert.Empty(factory.CreatedHosts);
        Assert.Empty(fixture.Factory.CreatedPages);
        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task ModalBranchHostReceivesModalContentPlacementForCreationAndReuse()
    {
        var factory = new RecordingBranchHostFactory(MauiBranchHostPlacement.ModalContent);
        var nestedFactory = new RecordingBranchHostFactory(MauiBranchHostPlacement.Nested);
        var fixture = new PresenterFixture(configurePresentation: options =>
        {
            options.BranchHosts.Add("modal-host", new MauiBranchHostRegistration(factory));
            options.BranchHosts.Add("nested-host", new MauiBranchHostRegistration(nestedFactory));
        });
        var nestedHost = new BranchHostNode(
            "nested-host",
            [new NavigationBranch("leaf", "Leaf", Stack("modal-stack", Entry("home")))],
            "leaf",
            "leaf");
        var modalHost = new BranchHostNode(
            "modal-host",
            [new NavigationBranch("home", "Home", nestedHost)],
            "home",
            "home");
        var state = new NavigationState(
            [
                new WindowNode(
                    "main",
                    Stack("root-stack", Entry("root")),
                    [new ModalNode("modal", Entry("modal-route"), modalHost)])
            ],
            "main");

        await fixture.Presenter.ApplyAsync(new NavigationPlan(state), Context(new TestPageRoute("home")));
        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(state),
            Context(new TestPageRoute("home"), state));

        Assert.Equal([MauiBranchHostPlacement.ModalContent], factory.CreationPlacements);
        RecordingBranchHost host = Assert.Single(factory.CreatedHosts);
        Assert.Equal(
            [MauiBranchHostPlacement.ModalContent, MauiBranchHostPlacement.ModalContent],
            host.AppliedPlacements);
        Assert.Equal([MauiBranchHostPlacement.Nested], nestedFactory.CreationPlacements);
        Assert.Equal(
            [MauiBranchHostPlacement.Nested, MauiBranchHostPlacement.Nested],
            Assert.Single(nestedFactory.CreatedHosts).AppliedPlacements);
        await fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task RetiringBranchHostRootReleasesItsLogicalModals()
    {
        var fixture = new PresenterFixture();
        var state = new NavigationState(
            [
                new WindowNode(
                    "main",
                    StoreBranchHost("home"),
                    [new ModalNode("cart", Entry("cart"))])
            ],
            "main");
        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(state),
            Context(new TestPageRoute("cart")));
        Page modalPage = Assert.Single(Assert.IsType<TabbedPage>(fixture.Presenter.CurrentPage).Navigation.ModalStack);

        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(NavigationState.Empty),
            Context(new TestPageRoute("empty"), state));

        Assert.Equal(1, fixture.Factory.ReleaseCountFor(modalPage));
        await fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task CustomNavigationPageHostOwnsItsTopologyBeforeItsPageSubtype()
    {
        var factory = new RecordingBranchHostFactory(
            MauiBranchHostPlacement.WindowRoot,
            static () => new NavigationPage(new ContentPage()));
        var fixture = new PresenterFixture(configurePresentation: options =>
            options.BranchHosts.Add("custom-root", new MauiBranchHostRegistration(factory)));
        var state = new BranchHostNode(
            "custom-root",
            [
                new NavigationBranch("home", "Home", Stack("home-stack", Entry("home"))),
                new NavigationBranch("catalog", "Catalog", Stack("catalog-stack", Entry("catalog")))
            ],
            "home",
            "home");

        await fixture.Presenter.ApplyAsync(Plan(state), Context(new TestPageRoute("home")));

        RecordingBranchHost host = Assert.Single(factory.CreatedHosts);
        Assert.IsType<NavigationPage>(host.Page);
        Assert.All(fixture.Factory.CreatedPages, page => Assert.Equal(0, fixture.Factory.ReleaseCountFor(page)));
        await fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task StackReplacesRegisteredNavigationPageBackedBranchHost()
    {
        var factory = new RecordingBranchHostFactory(
            MauiBranchHostPlacement.WindowRoot,
            static () =>
            {
                var infrastructureRoot = new ContentPage();
                MauiPresentationMetadata.SetRouteEntryId(infrastructureRoot, "home");
                return new NavigationPage(infrastructureRoot);
            });
        var fixture = new PresenterFixture(configurePresentation: options =>
            options.BranchHosts.Add("shared-host", new MauiBranchHostRegistration(factory)));
        var initial = new BranchHostNode(
            "shared-host",
            [new NavigationBranch("branch", "Branch", Stack("branch-stack", Entry("branch")))],
            "branch",
            "branch");
        await fixture.Presenter.ApplyAsync(Plan(initial), Context(new TestPageRoute("branch")));
        RecordingBranchHost host = Assert.Single(factory.CreatedHosts);
        var hostPage = Assert.IsType<NavigationPage>(host.Page);

        await fixture.Presenter.ApplyAsync(
            Plan(Stack("shared-host", Entry("home"))),
            Context(new TestPageRoute("home"), Plan(initial).TargetState));

        var stackPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        Assert.NotSame(hostPage, stackPage);
        Assert.Equal("home", MauiPresentationMetadata.GetRouteEntryId(stackPage.CurrentPage));
        Assert.Equal(1, host.DisposeCount);
        await fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task RetiredBranchHostPageIsForgottenFromNativeTreeEpoch()
    {
        var factory = new RecordingBranchHostFactory(MauiBranchHostPlacement.WindowRoot);
        var fixture = new PresenterFixture(configurePresentation: options =>
            options.BranchHosts.Add("custom-root", new MauiBranchHostRegistration(factory)));
        var initial = new BranchHostNode(
            "custom-root",
            [new NavigationBranch("home", "Home", Stack("home-stack", Entry("home")))],
            "home",
            "home");
        await fixture.Presenter.ApplyAsync(Plan(initial), Context(new TestPageRoute("home")));
        RecordingBranchHost host = Assert.Single(factory.CreatedHosts);

        await fixture.Presenter.ApplyAsync(
            Plan(Stack("replacement-stack", Entry("replacement"))),
            Context(new TestPageRoute("replacement"), Plan(initial).TargetState));

        MethodInfo canMutatePage = typeof(MauiNavigationPresenter).GetMethod(
            "CanMutatePage",
            BindingFlags.Instance | BindingFlags.NonPublic) ??
            throw new InvalidOperationException("CanMutatePage was not found.");
        Assert.False(Assert.IsType<bool>(canMutatePage.Invoke(fixture.Presenter, [host.Page])));
        Assert.Equal(1, host.DisposeCount);
        await fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task ModalStackReplacesRegisteredNavigationPageBackedBranchHost()
    {
        var factory = new RecordingBranchHostFactory(
            MauiBranchHostPlacement.ModalContent,
            static () =>
            {
                var infrastructureRoot = new ContentPage();
                MauiPresentationMetadata.SetRouteEntryId(infrastructureRoot, "home");
                return new NavigationPage(infrastructureRoot);
            });
        var fixture = new PresenterFixture(configurePresentation: options =>
            options.BranchHosts.Add("shared-host", new MauiBranchHostRegistration(factory)));
        var modalHost = new BranchHostNode(
            "shared-host",
            [new NavigationBranch("branch", "Branch", Stack("branch-stack", Entry("branch")))],
            "branch",
            "branch");
        var initial = new NavigationState(
            [new WindowNode(
                "main",
                Stack("root-stack", Entry("root")),
                [new ModalNode("modal", Entry("modal-route"), modalHost)])],
            "main");
        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(initial),
            Context(new TestPageRoute("branch")));
        RecordingBranchHost host = Assert.Single(factory.CreatedHosts);
        var hostPage = Assert.IsType<NavigationPage>(host.Page);

        var target = new NavigationState(
            [new WindowNode(
                "main",
                Stack("root-stack", Entry("root")),
                [new ModalNode("modal", Entry("modal-route"), Stack("shared-host", Entry("home")))])],
            "main");
        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(target),
            Context(new TestPageRoute("home"), initial));

        Page modalPage = Assert.Single(Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage).Navigation.ModalStack);
        var stackPage = Assert.IsType<NavigationPage>(modalPage);
        Assert.NotSame(hostPage, stackPage);
        Assert.Equal("home", MauiPresentationMetadata.GetRouteEntryId(stackPage.CurrentPage));
        Assert.Equal(1, host.DisposeCount);
        await fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task BranchHostMustRetainTheExactPagesSuppliedByThePresenter()
    {
        var factory = new RecordingBranchHostFactory(MauiBranchHostPlacement.WindowRoot)
        {
            SubstituteBranchPages = true
        };
        var fixture = new PresenterFixture(configurePresentation: options =>
            options.BranchHosts.Add("custom-root", new MauiBranchHostRegistration(factory)));
        var state = new BranchHostNode(
            "custom-root",
            [new NavigationBranch("home", "Home", Stack("home-stack", Entry("home")))],
            "home",
            "home");

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Presenter.ApplyAsync(Plan(state), Context(new TestPageRoute("home"))).AsTask());

        Assert.Contains("did not retain the supplied page", exception.Message, StringComparison.Ordinal);
        Assert.Equal(1, Assert.Single(factory.CreatedHosts).DisposeCount);
        Assert.All(fixture.Factory.CreatedPages, page => Assert.Equal(1, fixture.Factory.ReleaseCountFor(page)));
        await fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task CustomBranchHostCanContainNestedDefaultTabs()
    {
        var factory = new RecordingBranchHostFactory(MauiBranchHostPlacement.WindowRoot | MauiBranchHostPlacement.Nested);
        var fixture = new PresenterFixture(configurePresentation: options =>
            options.BranchHosts.Add(
                "custom-root",
                new MauiBranchHostRegistration(factory)));
        var nested = new BranchHostNode(
            "custom-root",
            [
                new NavigationBranch(
                    "home",
                    "Home",
                    new BranchHostNode(
                        "nested-tabs",
                        [new NavigationBranch("inner", "Inner", Stack("inner-stack", Entry("home")))],
                        "inner",
                        "inner")),
                new NavigationBranch("other", "Other", Stack("other-stack", Entry("other")))
            ],
            "home",
            "home");

        await fixture.Presenter.ApplyAsync(Plan(nested), Context(new TestPageRoute("home")));

        var customHost = Assert.IsType<RecordingBranchHost>(Assert.Single(factory.CreatedHosts));
        Assert.IsType<ContentPage>(customHost.Page);
        var nestedHost = Assert.IsType<TabbedPage>(customHost.Branches[0].Page);
        Assert.Equal("inner", MauiPresentationMetadata.GetBranchId(nestedHost.CurrentPage));
        Assert.Equal("home", customHost.SelectedBranchId);

        var selectionEvents = 0;
        customHost.SelectionChanged += (_, _) => selectionEvents++;
        NavigationReconciliation reconciliation = await ReconcileAfterNativeMutationAsync(
            fixture.Presenter,
            () =>
            {
                customHost.Select("other");
                return Task.CompletedTask;
            });
        Assert.Equal(1, selectionEvents);
        Assert.Equal("other", Assert.IsType<BranchHostNode>(reconciliation.TargetState.ActiveWindow?.Root).SelectedBranchId);
        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task BranchHostSelectionsDuringFailedPresentationReplayLatestSelection()
    {
        var factory = new RecordingBranchHostFactory(MauiBranchHostPlacement.WindowRoot);
        var fixture = new PresenterFixture(configurePresentation: options =>
            options.BranchHosts.Add("custom-root", new MauiBranchHostRegistration(factory)));
        BranchHostNode initial = new(
            "custom-root",
            [
                new NavigationBranch("home", "Home", Stack("home-stack", Entry("home"))),
                new NavigationBranch("other", "Other", Stack("other-stack", Entry("other")))
            ],
            "home",
            "home");

        NavigationPlan initialPlan = Plan(initial);
        await fixture.Presenter.ApplyAsync(initialPlan, Context(new TestPageRoute("home")));
        var host = Assert.Single(factory.CreatedHosts);
        host.SelectionsDuringApply = static selectedHost =>
        {
            selectedHost.Select("home");
            selectedHost.Select("other");
        };

        var reconciliations = new List<NavigationReconciliation>();
        var reconciliationCompletion = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Presenter.ReconciliationRequested += (_, args) =>
        {
            reconciliations.Add(args.Reconciliation);
            reconciliationCompletion.TrySetResult();
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Presenter.ApplyAsync(
            Plan(initial),
            Context(new TestPageRoute("home"), initialPlan.TargetState)).AsTask());

        await reconciliationCompletion.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(reconciliations);
        Assert.Equal(
            "other",
            Assert.IsType<BranchHostNode>(reconciliations[0].TargetState.ActiveWindow?.Root).SelectedBranchId);
        Assert.Equal("home", host.SelectedBranchId);
        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task ChangingUnmappedBranchHostIdReplacesTheHost()
    {
        var fixture = new PresenterFixture();
        BranchHostNode initial = StoreBranchHost("home");
        await fixture.Presenter.ApplyAsync(
            Plan(initial),
            Context(new TestPageRoute("home")));
        var initialPage = Assert.IsType<TabbedPage>(fixture.Presenter.CurrentPage);

        await fixture.Presenter.ApplyAsync(
            Plan(initial with { Id = "replacement-host" }),
            Context(new TestPageRoute("home"), fixture.PresenterState));

        var replacementPage = Assert.IsType<TabbedPage>(fixture.Presenter.CurrentPage);
        Assert.NotSame(initialPage, replacementPage);
        Assert.Equal("replacement-host", MauiPresentationMetadata.GetHostId(replacementPage));
        await fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task ShutdownEnumeratesCustomBranchesBeforeDisposingTheirHost()
    {
        var factory = new RecordingBranchHostFactory(MauiBranchHostPlacement.WindowRoot);
        var fixture = new PresenterFixture(configurePresentation: options =>
            options.BranchHosts.Add("custom-root", new MauiBranchHostRegistration(factory)));
        var state = new BranchHostNode(
            "custom-root",
            [new NavigationBranch("home", "Home", Stack("home-stack", Entry("home")))],
            "home",
            "home");
        await fixture.Presenter.ApplyAsync(Plan(state), Context(new TestPageRoute("home")));
        RecordingBranchHost host = Assert.Single(factory.CreatedHosts);

        await fixture.Presenter.StartShutdown();

        Assert.Equal(1, host.DisposeCount);
        Assert.False(host.BranchesReadAfterDispose);
        Assert.All(fixture.Factory.CreatedPages, page => Assert.Contains(page, fixture.Factory.ReleasedPages));
    }

    [Fact]
    public Task ShutdownWaitsForRootReplacementWhenClearThrows() =>
        AssertShutdownWaitsForTheWindowAsync(throwOnClear: true, destroyWindow: false);

    [Fact]
    public Task ShutdownWaitsForWindowDestructionWhenClearIsIgnored() =>
        AssertShutdownWaitsForTheWindowAsync(throwOnClear: false, destroyWindow: true);

    private static async Task AssertShutdownWaitsForTheWindowAsync(
        bool throwOnClear,
        bool destroyWindow)
    {
        var services = new ServiceCollection();
        services.AddScoped<PresentationScopeMarker>();
        using var provider = services.BuildServiceProvider();
        PresentationScopeMarker? marker = null;
        var options = new MauiRoutePresentationOptions { UseScopedPages = true };
        options.Pages.MapPage<TestPageRoute>((pageServices, _) =>
        {
            marker = pageServices.GetRequiredService<PresentationScopeMarker>();
            return new ContentPage();
        });
        var hostFactory = new RecordingBranchHostFactory(MauiBranchHostPlacement.WindowRoot);
        options.BranchHosts.Add("custom-root", new MauiBranchHostRegistration(hostFactory));
        var operations = new CountingNativeNavigationOperations();
        var leases = TestEntryLeases.Create();
        var presenter = new MauiNavigationPresenter(
            TestEntryLeases.Factory(provider, options, leases),
            presentationOptions: options,
            nativeOperations: operations);
        var state = new BranchHostNode(
            "custom-root",
            [new NavigationBranch("home", "Home", Stack("home-stack", Entry("home")))],
            "home",
            "home");
        await presenter.ApplyAsync(Plan(state), Context(new TestPageRoute("home")));
        var window = new Window();
        await presenter.AttachWindowAsync(window);
        RecordingBranchHost host = Assert.Single(hostFactory.CreatedHosts);
        var scope = Assert.IsType<PresentationScopeMarker>(marker);
        Assert.True(leases.TryGet("home", out var lease));
        lease.Retire();

        var clearAttempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        operations.ClearWindowPage = _ =>
        {
            clearAttempted.TrySetResult();
            if (throwOnClear)
                throw new InvalidOperationException("The window rejected its root clear.");
        };

        Task shutdown = presenter.StartShutdown();
        await clearAttempted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await MainThread.InvokeOnMainThreadAsync(() =>
        {
            Assert.Same(host.Page, window.Page);
            Assert.False(shutdown.IsCompleted);
            Assert.Equal(0, host.DisposeCount);
            Assert.Equal(0, scope.DisposeCount);

            if (destroyWindow)
                ((Microsoft.Maui.IWindow)window).Destroying();
            else
                window.Page = new ContentPage();
        });

        await shutdown.WaitAsync(TimeSpan.FromSeconds(5));
        await lease.Released.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, host.DisposeCount);
        Assert.Equal(1, scope.DisposeCount);
        Assert.Null(presenter.AttachedWindow);
    }

    [Fact]
    public async Task RootFlyoutCanContainDefaultTabsAndCustomBranchHosts()
    {
        var customFactory = new RecordingBranchHostFactory(MauiBranchHostPlacement.Nested);
        var fixture = new PresenterFixture(configurePresentation: options =>
        {
            options.BranchHosts.Add(
                "root-flyout",
                new MauiBranchHostRegistration(new MauiFlyoutBranchHostFactory("Navigate")));
            options.BranchHosts.Add(
                "custom-workspace",
                new MauiBranchHostRegistration(customFactory));
        });
        var root = new BranchHostNode(
            "root-flyout",
            [
                new NavigationBranch(
                    "tabs",
                    "Tabs",
                    new BranchHostNode(
                        "nested-tabs",
                        [new NavigationBranch("home", "Home", Stack("home-stack", Entry("home")))],
                        "home",
                        "home")),
                new NavigationBranch(
                    "workspace",
                    "Workspace",
                    new BranchHostNode(
                        "custom-workspace",
                        [new NavigationBranch("editor", "Editor", Stack("editor-stack", Entry("editor")))],
                        "editor",
                        "editor"))
            ],
            "tabs",
            "tabs");

        await fixture.Presenter.ApplyAsync(Plan(root), Context(new TestPageRoute("home")));

        var flyout = Assert.IsType<MauiBranchFlyoutPage>(fixture.Presenter.CurrentPage);
        Assert.IsType<TabbedPage>(flyout.Branches[0].Page);
        RecordingBranchHost customHost = Assert.Single(customFactory.CreatedHosts);
        Assert.Same(customHost.Page, flyout.Branches[1].Page);
        Assert.IsType<ContentPage>(customHost.Page);
        Assert.Same(flyout.Branches[0].Page, flyout.Detail);

        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task BuiltInBranchHostApplyDoesNotRaiseSelectionChanged()
    {
        BranchHostNode branchHost = StoreBranchHost("home");
        var branches = new[]
        {
            new MauiBranchHostBranch("home", "Home", new ContentPage()),
            new MauiBranchHostBranch("catalog", "Catalog", new ContentPage())
        };
        var context = new MauiBranchHostCreationContext(
            branchHost,
            MauiBranchHostPlacement.WindowRoot,
            Context(new TestPageRoute("home")),
            new ServiceCollection().BuildServiceProvider());

        IMauiBranchHost tabHost = await new MauiTabbedBranchHostFactory().CreateAsync(context);
        var tabEvents = 0;
        tabHost.SelectionChanged += (_, _) => tabEvents++;
        await (await tabHost.ApplyAsync(new MauiBranchHostUpdateContext(
            branchHost,
            MauiBranchHostPlacement.WindowRoot,
            branches,
            "catalog",
            context.PresentationContext))).CommitAsync();
        Assert.Equal(0, tabEvents);
        Assert.IsType<TabbedPage>(tabHost.Page).CurrentPage = branches[0].Page;
        Assert.Equal(1, tabEvents);
        await tabHost.DisposeAsync();

        var flyoutBranches = new[]
        {
            new MauiBranchHostBranch("home", "Home", new ContentPage()),
            new MauiBranchHostBranch("catalog", "Catalog", new ContentPage())
        };
        IMauiBranchHost flyoutHost = await new MauiFlyoutBranchHostFactory("Menu").CreateAsync(context);
        var flyoutEvents = 0;
        flyoutHost.SelectionChanged += (_, _) => flyoutEvents++;
        await (await flyoutHost.ApplyAsync(new MauiBranchHostUpdateContext(
            branchHost,
            MauiBranchHostPlacement.WindowRoot,
            flyoutBranches,
            "catalog",
            context.PresentationContext))).CommitAsync();
        Assert.Equal(0, flyoutEvents);
        Assert.IsType<MauiBranchFlyoutPage>(flyoutHost.Page).RequestBranchSelection("home");
        Assert.Equal(1, flyoutEvents);
        await flyoutHost.DisposeAsync();
    }

    [Fact]
    public async Task TabbedBranchHostFactoryUsesApplicationPageDelegate()
    {
        BranchHostNode branchHost = StoreBranchHost("home");
        var expectedPage = new TabbedPage();
        MauiBranchHostCreationContext? observedContext = null;
        var factory = new MauiTabbedBranchHostFactory(context =>
        {
            observedContext = context;
            return expectedPage;
        });
        var creationContext = new MauiBranchHostCreationContext(
            branchHost,
            MauiBranchHostPlacement.WindowRoot,
            Context(new TestPageRoute("home")),
            new ServiceCollection().BuildServiceProvider());

        IMauiBranchHost host = await factory.CreateAsync(creationContext);

        Assert.Same(creationContext, observedContext);
        Assert.Same(expectedPage, host.Page);
        await host.DisposeAsync();
    }

    [Fact]
    public async Task BranchHostCommitFailureRollsBackReusableCustomHost()
    {
        var factory = new RecordingBranchHostFactory(MauiBranchHostPlacement.WindowRoot);
        var fixture = new PresenterFixture(configurePresentation: options =>
            options.BranchHosts.Add("custom-root", new MauiBranchHostRegistration(factory)));
        BranchHostNode homeState = new(
            "custom-root",
            [
                new NavigationBranch("home", "Home", Stack("home-stack", Entry("home"))),
                new NavigationBranch("other", "Other", Stack("other-stack", Entry("other")))
            ],
            "home",
            "home");
        await fixture.Presenter.ApplyAsync(Plan(homeState), Context(new TestPageRoute("home")));
        var host = Assert.Single(factory.CreatedHosts);
        factory.FailNextCommit = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Presenter.ApplyAsync(
            Plan(homeState with { SelectedBranchId = "other" }),
            Context(new TestPageRoute("other"), fixture.PresenterState)).AsTask());

        Assert.Same(host, Assert.Single(factory.CreatedHosts));
        Assert.Equal("home", host.SelectedBranchId);
        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task BranchHostAppliesStackRootIconsToGeneratedNavigationPageTabs()
    {
        var homeIcon = new FontImageSource { Glyph = "home" };
        var catalogIcon = new FontImageSource { Glyph = "catalog" };
        var fixture = new PresenterFixture(
            createPage: entry => new ContentPage
            {
                Title = $"Root {entry.Id}",
                IconImageSource = entry.Id == "home" ? homeIcon : catalogIcon,
                Content = new Label { Text = entry.Id }
            });
        var branchHost = new BranchHostNode(
            "store-branchHost",
            new[]
            {
                new NavigationBranch("home", "Home", Stack("home-stack", Entry("home"))),
                new NavigationBranch("catalog", "Catalog", Stack("catalog-stack", Entry("catalog")))
            },
            "catalog",
            "catalog");

        await fixture.Presenter.ApplyAsync(
            Plan(branchHost),
            Context(new TestPageRoute("catalog")));

        var tabbedPage = Assert.IsType<TabbedPage>(fixture.Presenter.CurrentPage);
        var homeBranch = Assert.IsType<NavigationPage>(tabbedPage.Children[0]);
        var catalogBranch = Assert.IsType<NavigationPage>(tabbedPage.Children[1]);

        Assert.Same(homeIcon, homeBranch.IconImageSource);
        Assert.Same(catalogIcon, catalogBranch.IconImageSource);

        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task BranchHostKeepsBranchTitlesAuthoritativeWhenApplyingRootIcons()
    {
        var fixture = new PresenterFixture(
            createPage: entry => new ContentPage
            {
                Title = $"Root {entry.Id}",
                IconImageSource = new FontImageSource { Glyph = entry.Id },
                Content = new Label { Text = entry.Id }
            });
        var branchHost = new BranchHostNode(
            "store-branchHost",
            new[]
            {
                new NavigationBranch("home", "Home", Stack("home-stack", Entry("home"))),
                new NavigationBranch("catalog", "Catalog", Stack("catalog-stack", Entry("catalog")))
            },
            "catalog",
            "catalog");

        await fixture.Presenter.ApplyAsync(
            Plan(branchHost),
            Context(new TestPageRoute("catalog")));

        var tabbedPage = Assert.IsType<TabbedPage>(fixture.Presenter.CurrentPage);
        var homeBranch = Assert.IsType<NavigationPage>(tabbedPage.Children[0]);
        var catalogBranch = Assert.IsType<NavigationPage>(tabbedPage.Children[1]);

        Assert.Equal("Home", homeBranch.Title);
        Assert.Equal("Catalog", catalogBranch.Title);
        Assert.Equal("Root home", homeBranch.Navigation.NavigationStack[0].Title);
        Assert.Equal("Root catalog", catalogBranch.Navigation.NavigationStack[0].Title);

        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task BranchHostRefreshesGeneratedNavigationPageTabIconWhenRootPageIsReused()
    {
        var initialIcon = new FontImageSource { Glyph = "home-initial" };
        var updatedIcon = new FontImageSource { Glyph = "home-updated" };
        var fixture = new PresenterFixture(
            createPage: entry => new ContentPage
            {
                Title = entry.Id,
                IconImageSource = initialIcon,
                Content = new Label { Text = entry.Id }
            },
            updatePage: (page, entry, _) =>
            {
                if (entry.Id == "home")
                {
                    page.IconImageSource = updatedIcon;
                }
            });
        var branchHost = new BranchHostNode(
            "store-branchHost",
            new[]
            {
                new NavigationBranch("home", "Home", Stack("home-stack", Entry("home"))),
                new NavigationBranch("catalog", "Catalog", Stack("catalog-stack", Entry("catalog")))
            },
            "home",
            "home");

        await fixture.Presenter.ApplyAsync(
            Plan(branchHost),
            Context(new TestPageRoute("home")));

        var tabbedPage = Assert.IsType<TabbedPage>(fixture.Presenter.CurrentPage);
        var homeBranch = Assert.IsType<NavigationPage>(tabbedPage.Children[0]);
        Assert.Same(initialIcon, homeBranch.IconImageSource);

        await fixture.Presenter.ApplyAsync(
            Plan(branchHost),
            Context(new TestPageRoute("home"), fixture.PresenterState));

        Assert.Same(homeBranch, tabbedPage.Children[0]);
        Assert.Same(updatedIcon, homeBranch.IconImageSource);

        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task GetTopPresentedPagePrefersTopModalPage()
    {
        var fixture = new PresenterFixture();
        IMauiPresentationState presentationState = fixture.Presenter;
        var root = Stack("schools", Entry("schools"));
        var stateWithModal = new NavigationState(
            new[] { new WindowNode("main", root, new[] { new ModalNode("cart-modal", Entry("cart-modal")) }) },
            "main");

        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(stateWithModal),
            Context(new TestPageRoute("cart-modal")));

        var navigationPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        var modalPage = Assert.Single(navigationPage.Navigation.ModalStack);

        Assert.Same(modalPage, presentationState.GetTopPresentedPage());

        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task RootlessWindowWithModalUsesSyntheticHostAndPresentsModal()
    {
        var fixture = new PresenterFixture();
        IMauiPresentationState presentationState = fixture.Presenter;
        var state = new NavigationState(
            new[]
            {
                new WindowNode(
                    "main",
                    null,
                    new[]
                    {
                        new ModalNode("cart-modal", Entry("cart-modal"))
                    })
            },
            "main");

        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(state),
            Context(new TestPageRoute("cart-modal")));

        var rootPage = Assert.IsType<ContentPage>(fixture.Presenter.CurrentPage);
        var modalPage = Assert.Single(rootPage.Navigation.ModalStack);
        Assert.NotSame(rootPage, modalPage);
        Assert.Same(modalPage, presentationState.GetTopPresentedPage());

        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task ReplacingStackRootReleasesOldStackPages()
    {
        var fixture = new PresenterFixture();

        await fixture.Presenter.ApplyAsync(
            Plan(Stack("schools", Entry("schools"), Entry("school-riverside"))),
            Context(new TestPageRoute("school-riverside")));

        var firstStackPages = fixture.Factory.CreatedPages.ToArray();

        await fixture.Presenter.ApplyAsync(
            Plan(Stack("account", Entry("account"))),
            Context(new TestPageRoute("account"), fixture.PresenterState));

        Assert.All(firstStackPages, page => Assert.Equal(1, fixture.Factory.ReleaseCountFor(page)));
        Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);

        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task ReusedStackPageReceivesUpdatedRouteEntryWithoutRecreation()
    {
        var fixture = new PresenterFixture();

        await fixture.Presenter.ApplyAsync(
            Plan(Stack("play", new RouteEntry("play-root", new TestPageRoute("hub")))),
            Context(new TestPageRoute("hub")));

        var firstNavigationPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        var retainedPage = Assert.Single(firstNavigationPage.Navigation.NavigationStack);

        await fixture.Presenter.ApplyAsync(
            Plan(Stack("play", new RouteEntry("play-root", new TestPageRoute("missions")))),
            Context(new TestPageRoute("missions"), fixture.PresenterState));

        var secondNavigationPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        Assert.Same(retainedPage, Assert.Single(secondNavigationPage.Navigation.NavigationStack));
        Assert.Equal(1, fixture.Factory.UpdateCountFor(retainedPage));
        Assert.Equal("missions", Assert.IsType<TestPageRoute>(fixture.Factory.LastUpdatedEntryFor(retainedPage)!.Route).Name);
        Assert.True(fixture.Factory.LastUpdateContextFor(retainedPage)?.IsNavigationTarget);
        Assert.Equal(MauiRoutePageReuseKind.ExplicitTarget, fixture.Factory.LastUpdateContextFor(retainedPage)?.ReuseKind);
        Assert.Single(fixture.Factory.CreatedPages);
        Assert.Empty(fixture.Factory.ReleasedPages);

        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task RetainedParentStackPageIsNotMarkedAsNavigationTargetWhenChildIsPushed()
    {
        var fixture = new PresenterFixture();

        await fixture.Presenter.ApplyAsync(
            Plan(Stack("play", new RouteEntry("play-root", new TestPageRoute("hub")))),
            Context(new TestPageRoute("hub")));

        var firstNavigationPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        var retainedPage = Assert.Single(firstNavigationPage.Navigation.NavigationStack);

        await fixture.Presenter.ApplyAsync(
            Plan(Stack(
                "play",
                new RouteEntry("play-root", new TestPageRoute("hub")),
                Entry("mission-detail"))),
            Context(new TestPageRoute("mission-detail"), fixture.PresenterState));

        var secondNavigationPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        Assert.Same(retainedPage, secondNavigationPage.Navigation.NavigationStack[0]);
        Assert.Equal(1, fixture.Factory.UpdateCountFor(retainedPage));
        Assert.False(fixture.Factory.LastUpdateContextFor(retainedPage)?.IsNavigationTarget);
        Assert.Equal(MauiRoutePageReuseKind.NonTargetReuse, fixture.Factory.LastUpdateContextFor(retainedPage)?.ReuseKind);

        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task ReusedTopStackPageIsMarkedAsResurfacedTargetWhenPageAboveItIsPopped()
    {
        var fixture = new PresenterFixture();
        var initialState = new NavigationState(
            new[]
            {
                new WindowNode(
                    "main",
                    Stack("play", new RouteEntry("play-root", new TestPageRoute("hub")), Entry("mission-detail")))
            },
            "main");
        var updatedState = new NavigationState(
            new[]
            {
                new WindowNode(
                    "main",
                    Stack("play", new RouteEntry("play-root", new TestPageRoute("hub"))))
            },
            "main");

        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(initialState),
            Context(new TestPageRoute("mission-detail"), NavigationState.Empty));

        var initialNavigationPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        var retainedPage = initialNavigationPage.Navigation.NavigationStack[0];

        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(updatedState),
            Context(new TestPageRoute("hub"), initialState));

        var updatedNavigationPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        Assert.Same(retainedPage, Assert.Single(updatedNavigationPage.Navigation.NavigationStack));
        Assert.Equal(1, fixture.Factory.UpdateCountFor(retainedPage));
        Assert.True(fixture.Factory.LastUpdateContextFor(retainedPage)?.IsNavigationTarget);
        Assert.Equal(MauiRoutePageReuseKind.ResurfacedTarget, fixture.Factory.LastUpdateContextFor(retainedPage)?.ReuseKind);

        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task ReusedTopModalPageIsMarkedAsNavigationTarget()
    {
        var fixture = new PresenterFixture();
        var root = Stack("schools", Entry("schools"));
        var initialState = new NavigationState(
            new[]
            {
                new WindowNode(
                    "main",
                    root,
                    new[]
                    {
                        new ModalNode(
                            "cart-modal",
                            new RouteEntry("cart-modal-route", new TestPageRoute("cart")))
                    })
            },
            "main");
        var updatedState = new NavigationState(
            new[]
            {
                new WindowNode(
                    "main",
                    root,
                    new[]
                    {
                        new ModalNode(
                            "cart-modal",
                            new RouteEntry("cart-modal-route", new TestPageRoute("cart-updated")))
                    })
            },
            "main");

        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(initialState),
            Context(new TestPageRoute("cart"), NavigationState.Empty));

        var navigationPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        var retainedModalPage = Assert.Single(navigationPage.Navigation.ModalStack);

        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(updatedState),
            Context(new TestPageRoute("cart-updated"), initialState));

        var updatedNavigationPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        Assert.Same(retainedModalPage, Assert.Single(updatedNavigationPage.Navigation.ModalStack));
        Assert.Equal(1, fixture.Factory.UpdateCountFor(retainedModalPage));
        Assert.True(fixture.Factory.LastUpdateContextFor(retainedModalPage)?.IsNavigationTarget);
        Assert.Equal(MauiRoutePageReuseKind.ExplicitTarget, fixture.Factory.LastUpdateContextFor(retainedModalPage)?.ReuseKind);
        Assert.Equal("cart-updated", Assert.IsType<TestPageRoute>(fixture.Factory.LastUpdatedEntryFor(retainedModalPage)!.Route).Name);

        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task ReusedModalIdWithDifferentRouteEntryIdRebuildsRouteOnlyModalPage()
    {
        var fixture = new PresenterFixture();
        var root = Stack("schools", Entry("schools"));
        var initialState = new NavigationState(
            new[]
            {
                new WindowNode(
                    "main",
                    root,
                    new[]
                    {
                        new ModalNode(
                            "cart-modal",
                            new RouteEntry("cart-modal-v1", new TestPageRoute("cart")))
                    })
            },
            "main");
        var updatedState = new NavigationState(
            new[]
            {
                new WindowNode(
                    "main",
                    root,
                    new[]
                    {
                        new ModalNode(
                            "cart-modal",
                            new RouteEntry("cart-modal-v2", new TestPageRoute("cart-updated")))
                    })
            },
            "main");

        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(initialState),
            Context(new TestPageRoute("cart"), NavigationState.Empty));

        var initialNavigationPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        var initialModalPage = Assert.Single(initialNavigationPage.Navigation.ModalStack);

        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(updatedState),
            Context(new TestPageRoute("cart-updated"), initialState));

        var updatedNavigationPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        var updatedModalPage = Assert.Single(updatedNavigationPage.Navigation.ModalStack);
        Assert.NotSame(initialModalPage, updatedModalPage);
        Assert.Equal(1, fixture.Factory.ReleaseCountFor(initialModalPage));

        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task ReusedTopModalPageIsMarkedAsResurfacedTargetWhenModalAboveItIsDismissed()
    {
        var fixture = new PresenterFixture();
        var root = Stack("schools", Entry("schools"));
        var initialState = new NavigationState(
            new[]
            {
                new WindowNode(
                    "main",
                    root,
                    new[]
                    {
                        new ModalNode(
                            "cart-modal",
                            new RouteEntry("cart-modal-route", new TestPageRoute("cart"))),
                        new ModalNode(
                            "detail-modal",
                            new RouteEntry("detail-modal-route", new TestPageRoute("detail")))
                    })
            },
            "main");
        var updatedState = new NavigationState(
            new[]
            {
                new WindowNode(
                    "main",
                    root,
                    new[]
                    {
                        new ModalNode(
                            "cart-modal",
                            new RouteEntry("cart-modal-route", new TestPageRoute("cart")))
                    })
            },
            "main");

        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(initialState),
            Context(new TestPageRoute("detail"), NavigationState.Empty));

        var initialNavigationPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        var retainedModalPage = initialNavigationPage.Navigation.ModalStack[0];

        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(updatedState),
            Context(new TestPageRoute("cart"), initialState));

        var updatedNavigationPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        Assert.Same(retainedModalPage, Assert.Single(updatedNavigationPage.Navigation.ModalStack));
        Assert.Equal(1, fixture.Factory.UpdateCountFor(retainedModalPage));
        Assert.True(fixture.Factory.LastUpdateContextFor(retainedModalPage)?.IsNavigationTarget);
        Assert.Equal(MauiRoutePageReuseKind.ResurfacedTarget, fixture.Factory.LastUpdateContextFor(retainedModalPage)?.ReuseKind);

        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task ReusedModalContentRootIsReconciledInPlaceWhenCompatibilityMatches()
    {
        var fixture = new PresenterFixture();
        var root = Stack("schools", Entry("schools"));
        var initialState = new NavigationState(
            new[]
            {
                new WindowNode(
                    "main",
                    root,
                    new[]
                    {
                        new ModalNode(
                            "cart-modal",
                            new RouteEntry("cart-modal-route", new TestPageRoute("cart-shell")),
                            Stack(
                                "cart-stack",
                                new RouteEntry("cart-root", new TestPageRoute("cart")),
                                new RouteEntry("cart-detail", new TestPageRoute("cart-detail"))))
                    })
            },
            "main");
        var updatedState = new NavigationState(
            new[]
            {
                new WindowNode(
                    "main",
                    root,
                    new[]
                    {
                        new ModalNode(
                            "cart-modal",
                            new RouteEntry("cart-modal-route", new TestPageRoute("cart-shell")),
                            Stack(
                                "cart-stack",
                                new RouteEntry("cart-root", new TestPageRoute("cart")),
                                new RouteEntry("cart-detail", new TestPageRoute("cart-detail-updated"))))
                    })
            },
            "main");

        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(initialState),
            Context(new TestPageRoute("cart-detail"), NavigationState.Empty));

        var rootNavigationPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        var retainedModalPage = Assert.IsType<NavigationPage>(Assert.Single(rootNavigationPage.Navigation.ModalStack));
        var retainedDetailPage = retainedModalPage.Navigation.NavigationStack[1];

        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(updatedState),
            Context(new TestPageRoute("cart-detail-updated"), initialState));

        var updatedRootNavigationPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        var updatedModalPage = Assert.IsType<NavigationPage>(Assert.Single(updatedRootNavigationPage.Navigation.ModalStack));
        Assert.Same(retainedModalPage, updatedModalPage);
        Assert.Same(retainedDetailPage, updatedModalPage.Navigation.NavigationStack[1]);
        Assert.Equal(1, fixture.Factory.UpdateCountFor(retainedDetailPage));
        Assert.Equal(
            "cart-detail-updated",
            Assert.IsType<TestPageRoute>(fixture.Factory.LastUpdatedEntryFor(retainedDetailPage)!.Route).Name);

        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task ReusedNestedRouteOnlyModalUpdatesVisiblePageWithoutRecreation()
    {
        var fixture = new PresenterFixture();
        var root = Stack("schools", Entry("schools"));
        var initialState = new NavigationState(
            new[]
            {
                new WindowNode(
                    "main",
                    root,
                    new[]
                    {
                        new ModalNode(
                            "outer-modal",
                            new RouteEntry("outer-route", new TestPageRoute("outer-shell")),
                            new ModalNode(
                                "inner-modal",
                                new RouteEntry("inner-route", new TestPageRoute("inner-v1"))))
                    })
            },
            "main");
        var updatedState = new NavigationState(
            new[]
            {
                new WindowNode(
                    "main",
                    root,
                    new[]
                    {
                        new ModalNode(
                            "outer-modal",
                            new RouteEntry("outer-route", new TestPageRoute("outer-shell")),
                            new ModalNode(
                                "inner-modal",
                                new RouteEntry("inner-route", new TestPageRoute("inner-v2"))))
                    })
            },
            "main");

        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(initialState),
            Context(new TestPageRoute("inner-v1"), NavigationState.Empty));

        var rootNavigationPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        var retainedModalPage = Assert.Single(rootNavigationPage.Navigation.ModalStack);
        int createdPageCount = fixture.Factory.CreatedPages.Count;

        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(updatedState),
            Context(new TestPageRoute("inner-v2"), initialState));

        Assert.Same(retainedModalPage, Assert.Single(rootNavigationPage.Navigation.ModalStack));
        Assert.Equal(createdPageCount, fixture.Factory.CreatedPages.Count);
        Assert.Equal(0, fixture.Factory.ReleaseCountFor(retainedModalPage));
        Assert.Equal(1, fixture.Factory.UpdateCountFor(retainedModalPage));
        Assert.Equal(MauiRoutePageReuseKind.ExplicitTarget, fixture.Factory.LastUpdateContextFor(retainedModalPage)?.ReuseKind);
        Assert.Equal("inner-v2", Assert.IsType<TestPageRoute>(fixture.Factory.LastUpdatedEntryFor(retainedModalPage)!.Route).Name);

        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task ReusedNestedRouteOnlyModalIsMarkedAsResurfacedWhenModalAboveItIsDismissed()
    {
        var fixture = new PresenterFixture();
        var root = Stack("schools", Entry("schools"));
        var initialState = new NavigationState(
            new[]
            {
                new WindowNode(
                    "main",
                    root,
                    new[]
                    {
                        new ModalNode(
                            "outer-modal",
                            new RouteEntry("outer-route", new TestPageRoute("outer-shell")),
                            new ModalNode(
                                "inner-modal",
                                new RouteEntry("inner-route", new TestPageRoute("inner-v1")))),
                        new ModalNode(
                            "detail-modal",
                            new RouteEntry("detail-route", new TestPageRoute("detail")))
                    })
            },
            "main");
        var updatedState = new NavigationState(
            new[]
            {
                new WindowNode(
                    "main",
                    root,
                    new[]
                    {
                        new ModalNode(
                            "outer-modal",
                            new RouteEntry("outer-route", new TestPageRoute("outer-shell")),
                            new ModalNode(
                                "inner-modal",
                                new RouteEntry("inner-route", new TestPageRoute("inner-v2"))))
                    })
            },
            "main");

        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(initialState),
            Context(new TestPageRoute("detail"), NavigationState.Empty));

        var rootNavigationPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        var retainedModalPage = rootNavigationPage.Navigation.ModalStack[0];
        var dismissedModalPage = rootNavigationPage.Navigation.ModalStack[1];
        int createdPageCount = fixture.Factory.CreatedPages.Count;

        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(updatedState),
            Context(new TestPageRoute("inner-v2"), initialState));

        Assert.Same(retainedModalPage, Assert.Single(rootNavigationPage.Navigation.ModalStack));
        Assert.Equal(createdPageCount, fixture.Factory.CreatedPages.Count);
        Assert.Equal(0, fixture.Factory.ReleaseCountFor(retainedModalPage));
        Assert.Equal(1, fixture.Factory.ReleaseCountFor(dismissedModalPage));
        Assert.Equal(1, fixture.Factory.UpdateCountFor(retainedModalPage));
        Assert.Equal(MauiRoutePageReuseKind.ResurfacedTarget, fixture.Factory.LastUpdateContextFor(retainedModalPage)?.ReuseKind);
        Assert.Equal("inner-v2", Assert.IsType<TestPageRoute>(fixture.Factory.LastUpdatedEntryFor(retainedModalPage)!.Route).Name);

        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task ReusedNestedStackModalIsMarkedAsResurfacedWhenModalAboveItIsDismissed()
    {
        var fixture = new PresenterFixture();
        var root = Stack("schools", Entry("schools"));
        var initialState = new NavigationState(
            new[]
            {
                new WindowNode(
                    "main",
                    root,
                    new[]
                    {
                        new ModalNode(
                            "outer-modal",
                            new RouteEntry("outer-route", new TestPageRoute("outer-shell")),
                            Stack(
                                "inner-stack",
                                new RouteEntry("inner-root", new TestPageRoute("inner")),
                                new RouteEntry("inner-detail", new TestPageRoute("detail-v1")))),
                        new ModalNode(
                            "detail-modal",
                            new RouteEntry("detail-route", new TestPageRoute("detail")))
                    })
            },
            "main");
        var updatedState = new NavigationState(
            new[]
            {
                new WindowNode(
                    "main",
                    root,
                    new[]
                    {
                        new ModalNode(
                            "outer-modal",
                            new RouteEntry("outer-route", new TestPageRoute("outer-shell")),
                            Stack(
                                "inner-stack",
                                new RouteEntry("inner-root", new TestPageRoute("inner")),
                                new RouteEntry("inner-detail", new TestPageRoute("detail-v2"))))
                    })
            },
            "main");

        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(initialState),
            Context(new TestPageRoute("detail"), NavigationState.Empty));

        var rootNavigationPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        var retainedModalPage = Assert.IsType<NavigationPage>(rootNavigationPage.Navigation.ModalStack[0]);
        var retainedDetailPage = retainedModalPage.Navigation.NavigationStack[1];
        var dismissedModalPage = rootNavigationPage.Navigation.ModalStack[1];
        int createdPageCount = fixture.Factory.CreatedPages.Count;

        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(updatedState),
            Context(new TestPageRoute("detail-v2"), initialState));

        Assert.Same(retainedModalPage, Assert.Single(rootNavigationPage.Navigation.ModalStack));
        Assert.Same(retainedDetailPage, retainedModalPage.Navigation.NavigationStack[1]);
        Assert.Equal(createdPageCount, fixture.Factory.CreatedPages.Count);
        Assert.Equal(0, fixture.Factory.ReleaseCountFor(retainedDetailPage));
        Assert.Equal(1, fixture.Factory.ReleaseCountFor(dismissedModalPage));
        Assert.Equal(1, fixture.Factory.UpdateCountFor(retainedDetailPage));
        Assert.Equal(
            MauiRoutePageReuseKind.ResurfacedTarget,
            fixture.Factory.LastUpdateContextFor(retainedDetailPage)?.ReuseKind);
        Assert.Equal(
            "detail-v2",
            Assert.IsType<TestPageRoute>(fixture.Factory.LastUpdatedEntryFor(retainedDetailPage)!.Route).Name);

        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task ReusedModalIdWithIncompatibleContentRootRebuildsModalSuffix()
    {
        var fixture = new PresenterFixture();
        var root = Stack("schools", Entry("schools"));
        var initialState = new NavigationState(
            new[]
            {
                new WindowNode(
                    "main",
                    root,
                    new[]
                    {
                        new ModalNode(
                            "cart-modal",
                            new RouteEntry("cart-modal-route", new TestPageRoute("cart-shell")),
                            Stack(
                                "cart-stack",
                                new RouteEntry("cart-root", new TestPageRoute("cart")),
                                new RouteEntry("cart-detail", new TestPageRoute("cart-detail"))))
                    })
            },
            "main");
        var updatedState = new NavigationState(
            new[]
            {
                new WindowNode(
                    "main",
                    root,
                    new[]
                    {
                        new ModalNode(
                            "cart-modal",
                            new RouteEntry("cart-modal-route", new TestPageRoute("cart-shell")),
                            new BranchHostNode(
                                "cart-branchHost",
                                new[]
                                {
                                    new NavigationBranch("summary", "Summary", Stack("summary-stack", Entry("summary"))),
                                    new NavigationBranch("history", "History", Stack("history-stack", Entry("history")))
                                },
                                "summary",
                                "summary"))
                    })
            },
            "main");

        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(initialState),
            Context(new TestPageRoute("cart-detail"), NavigationState.Empty));

        var rootNavigationPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        var initialModalPage = Assert.IsType<NavigationPage>(Assert.Single(rootNavigationPage.Navigation.ModalStack));
        var releasedPages = initialModalPage.Navigation.NavigationStack.ToArray();

        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(updatedState),
            Context(new TestPageRoute("summary"), initialState));

        var updatedRootNavigationPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        var updatedModalPage = Assert.IsType<TabbedPage>(Assert.Single(updatedRootNavigationPage.Navigation.ModalStack));
        Assert.NotSame(initialModalPage, updatedModalPage);
        Assert.All(releasedPages, page => Assert.Equal(1, fixture.Factory.ReleaseCountFor(page)));

        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task IsModalPresentedTracksNativeModalPresence()
    {
        var fixture = new PresenterFixture();
        IMauiPresentationState presentationState = fixture.Presenter;
        var root = Stack("schools", Entry("schools"));
        var stateWithModal = new NavigationState(
            new[] { new WindowNode("main", root, new[] { new ModalNode("cart-modal", Entry("cart-modal")) }) },
            "main");

        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(stateWithModal),
            Context(new TestPageRoute("cart-modal")));

        var navigationPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        var modalPage = Assert.Single(navigationPage.Navigation.ModalStack);

        Assert.True(presentationState.IsModalPresented(modalPage));

        await navigationPage.Navigation.PopModalAsync(animated: false);

        Assert.False(presentationState.IsModalPresented(modalPage));

        _ = fixture.Presenter.StartShutdown();
    }

    [UIFact]
    public Task RollbackPreservesNativeChangesStillQueued() =>
        AssertFailedPresentationPreservesNativeChangesAsync(failBeforeFold: true, failRollback: false);

    [UIFact]
    public Task RollbackPreservesNativeChangesAlreadyFolded() =>
        AssertFailedPresentationPreservesNativeChangesAsync(failBeforeFold: false, failRollback: false);

    [UIFact]
    public Task FullRecoveryPreservesNativeChangesWhenRollbackFails() =>
        AssertFailedPresentationPreservesNativeChangesAsync(failBeforeFold: true, failRollback: true);

    private static async Task AssertFailedPresentationPreservesNativeChangesAsync(bool failBeforeFold, bool failRollback)
    {
        var nativeOperations = new CountingNativeNavigationOperations();
        var verifier = new TogglePresentationVerifier { FailOnce = true };
        var dispatcher = new ControlledMainThreadDispatcher();
        var fixture = new PresenterFixture(
            nativeOperations: nativeOperations,
            presentationVerifier: verifier,
            mainThreadDispatcher: dispatcher);
        try
        {
            StackNode schools = Stack("schools", Entry("schools"), Entry("school-riverside"), Entry("school-middleton"));
            var cart = new ModalNode("cart", Entry("cart"));
            NavigationState original = ModalState(schools, cart);
            await fixture.Presenter.ApplyAsync(new NavigationPlan(original), Context(new TestPageRoute("cart")));
            var root = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
            Page cartPage = Assert.Single(root.Navigation.ModalStack);
            Page middletonPage = root.Navigation.NavigationStack[^1];
            var reconciliations = new List<NavigationReconciliation>();
            var reconciled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Presenter.ReconciliationRequested += (_, args) =>
            {
                reconciliations.Add(args.Reconciliation);
                reconciled.TrySetResult();
            };

            nativeOperations.AfterModalPush = async (host, promoPage) =>
            {
                nativeOperations.AfterModalPush = null;
                await DismissModalNativelyAsync(fixture, host, promoPage);
                await DismissModalNativelyAsync(fixture, host, cartPage);
                await root.Navigation.PopAsync(animated: false);
                if (failRollback)
                {
                    nativeOperations.AfterStackChange = () =>
                        throw new InvalidOperationException("Injected rollback failure.");
                }

                if (failBeforeFold)
                    throw new InvalidOperationException("Injected presentation failure.");
                verifier.Fail = true;
            };

            await Assert.ThrowsAsync<InvalidOperationException>(async () => await fixture.Presenter.ApplyAsync(
                new NavigationPlan(ModalState(schools, cart, new ModalNode("promo", Entry("promo")))),
                Context(new TestPageRoute("promo"), original)));
            dispatcher.RunPendingCallbacks();

            var restoredRoot = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
            Assert.Equal(!failRollback, ReferenceEquals(root, restoredRoot));
            Assert.Empty(restoredRoot.Navigation.ModalStack);
            string[] remainingEntries = ["schools", "school-riverside"];
            Assert.Equal(remainingEntries, restoredRoot.Navigation.NavigationStack.Select(MauiPresentationMetadata.GetRouteEntryId));
            Assert.Equal(1, fixture.Factory.ReleaseCountFor(cartPage));
            Assert.Equal(1, fixture.Factory.ReleaseCountFor(middletonPage));

            await reconciled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            dispatcher.RunPendingCallbacks();
            NavigationReconciliation reconciliation = Assert.Single(reconciliations);
            Assert.Equal(NavigationReconciliationSource.ModalDismissed, reconciliation.Source);
            Assert.Equal(new TestPageRoute("school-riverside"), reconciliation.Route);
            WindowNode window = Assert.IsType<WindowNode>(reconciliation.TargetState.ActiveWindow);
            Assert.Empty(window.Modals);
            Assert.Equal(remainingEntries, Assert.IsType<StackNode>(window.Root).Entries.Select(entry => entry.Id));
        }
        finally
        {
            await fixture.Presenter.StartShutdown();
        }
    }

    [UIFact]
    public async Task RollbackRestoresPagesRemovedByTheFailedPresentationWithAModalDismissalCandidate()
    {
        var verifier = new TogglePresentationVerifier { FailOnce = true };
        var dispatcher = new ControlledMainThreadDispatcher();
        var fixture = new PresenterFixture(presentationVerifier: verifier, mainThreadDispatcher: dispatcher);
        try
        {
            var window = new Window();
            await fixture.Presenter.AttachWindowAsync(window);
            var schools = Stack("schools", Entry("schools"), Entry("school-riverside"));
            var original = ModalState(schools, new ModalNode("cart", Entry("cart")));
            await fixture.Presenter.ApplyAsync(new NavigationPlan(original), Context(new TestPageRoute("cart")));
            var root = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
            Page cartPage = Assert.Single(root.Navigation.ModalStack);
            Page riversidePage = root.Navigation.NavigationStack[^1];
            var reconciliations = new List<NavigationReconciliation>();
            fixture.Presenter.ReconciliationRequested += (_, args) => reconciliations.Add(args.Reconciliation);
            var modalPoppedBeforeVerification = new List<bool>();
            window.ModalPopped += (_, args) =>
            {
                if (ReferenceEquals(cartPage, args.Modal))
                    modalPoppedBeforeVerification.Add(verifier.Fail);
            };

            fixture.Presenter.ScheduleModalDismissalReconciliation(cartPage);
            dispatcher.RunPendingCallbacks();
            Assert.Same(cartPage, Assert.Single(window.Navigation.ModalStack));
            Assert.Empty(reconciliations);

            verifier.Fail = true;
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await fixture.Presenter.ApplyAsync(
                new NavigationPlan(ModalState(Stack("schools", Entry("schools")))),
                Context(new TestPageRoute("schools"), original)));
            Assert.False(verifier.Fail);
            dispatcher.RunPendingCallbacks();

            Assert.True(Assert.Single(modalPoppedBeforeVerification));
            Assert.Same(cartPage, Assert.Single(root.Navigation.ModalStack));
            Assert.Same(riversidePage, root.Navigation.NavigationStack[^1]);
            Assert.Equal(0, fixture.Factory.ReleaseCountFor(cartPage));
            Assert.Equal(0, fixture.Factory.ReleaseCountFor(riversidePage));
            Assert.Empty(reconciliations);
        }
        finally
        {
            await fixture.Presenter.StartShutdown();
        }
    }

    [UIFact]
    public async Task RollbackKeepsARootlessWindowEmptyAfterItsLastModalIsDismissed()
    {
        var nativeOperations = new CountingNativeNavigationOperations();
        var verifier = new TogglePresentationVerifier { FailOnce = true };
        var fixture = new PresenterFixture(nativeOperations: nativeOperations, presentationVerifier: verifier);
        try
        {
            var cart = new ModalNode("cart", Entry("cart"));
            var original = new NavigationState([new WindowNode("main", null, [cart])], "main");
            await fixture.Presenter.ApplyAsync(new NavigationPlan(original), Context(new TestPageRoute("cart")));
            Page rootHost = Assert.IsType<ContentPage>(fixture.Presenter.CurrentPage);
            Page cartPage = Assert.Single(rootHost.Navigation.ModalStack);
            var reconciled = new TaskCompletionSource<NavigationReconciliation>(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Presenter.ReconciliationRequested += (_, args) => reconciled.TrySetResult(args.Reconciliation);

            nativeOperations.AfterModalPush = async (host, promoPage) =>
            {
                nativeOperations.AfterModalPush = null;
                await DismissModalNativelyAsync(fixture, host, promoPage);
                await DismissModalNativelyAsync(fixture, host, cartPage);
                verifier.Fail = true;
            };

            var target = new NavigationState(
                [new WindowNode("main", null, [cart, new ModalNode("promo", Entry("promo"))])], "main");
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await fixture.Presenter.ApplyAsync(
                new NavigationPlan(target), Context(new TestPageRoute("promo"), original)));

            Assert.Null(fixture.Presenter.CurrentPage);
            Assert.Equal(1, fixture.Factory.ReleaseCountFor(rootHost));
            Assert.Equal(1, fixture.Factory.ReleaseCountFor(cartPage));
            NavigationReconciliation reconciliation = await reconciled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(NavigationReconciliationSource.ModalDismissed, reconciliation.Source);
            Assert.Empty(Assert.IsType<WindowNode>(reconciliation.TargetState.ActiveWindow).Modals);
        }
        finally
        {
            await fixture.Presenter.StartShutdown();
        }
    }

    [UIFact]
    public async Task CancellationPreservesNativeStackPopAndReconcilesHostBack()
    {
        var nativeOperations = new CountingNativeNavigationOperations();
        var fixture = new PresenterFixture(nativeOperations: nativeOperations);
        using var cancellation = new CancellationTokenSource();
        try
        {
            NavigationPlan original = Plan(Stack("schools", Entry("schools"), Entry("school-riverside")));
            await fixture.Presenter.ApplyAsync(original, Context(new TestPageRoute("school-riverside")));
            var root = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
            Page riversidePage = root.Navigation.NavigationStack[^1];
            var reconciled = new TaskCompletionSource<NavigationReconciliation>(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Presenter.ReconciliationRequested += (_, args) => reconciled.TrySetResult(args.Reconciliation);

            nativeOperations.AfterStackChange = async () =>
            {
                await root.Navigation.PopAsync(animated: false);
                await root.Navigation.PopAsync(animated: false);
                cancellation.Cancel();
            };

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await fixture.Presenter.ApplyAsync(
                Plan(Stack("schools", Entry("schools"), Entry("school-riverside"), Entry("school-middleton"))),
                Context(new TestPageRoute("school-middleton"), original.TargetState),
                cancellation.Token));

            Assert.Same(root, fixture.Presenter.CurrentPage);
            Assert.Equal("schools", MauiPresentationMetadata.GetRouteEntryId(Assert.Single(root.Navigation.NavigationStack)));
            Assert.Equal(1, fixture.Factory.ReleaseCountFor(riversidePage));
            NavigationReconciliation reconciliation = await reconciled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(NavigationReconciliationSource.HostBack, reconciliation.Source);
            Assert.Equal(new TestPageRoute("schools"), reconciliation.Route);
        }
        finally
        {
            await fixture.Presenter.StartShutdown();
        }
    }

    [UIFact]
    public async Task NativeModalDismissalReconcilesAndReleasesTheModal()
    {
        var fixture = new PresenterFixture();
        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(ModalState(Stack("schools", Entry("schools")), new ModalNode("cart", Entry("cart")))),
            Context(new TestPageRoute("cart")));
        var root = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        Page cartPage = Assert.Single(root.Navigation.ModalStack);

        var reconciliation = await ReconcileAfterNativeMutationAsync(
            fixture.Presenter,
            async () =>
            {
                await root.Navigation.PopModalAsync(animated: false);
                fixture.Presenter.ScheduleModalDismissalReconciliation(cartPage);
            });

        Assert.Equal(NavigationReconciliationSource.ModalDismissed, reconciliation.Source);
        Assert.Empty(Assert.IsType<WindowNode>(reconciliation.TargetState.ActiveWindow).Modals);
        Assert.Equal(1, fixture.Factory.ReleaseCountFor(cartPage));
        await fixture.Presenter.StartShutdown();
    }

    [UIFact]
    public async Task NativeModalDismissalBeforeAFailedPresentationIsStillReconciled()
    {
        var verifier = new TogglePresentationVerifier { FailOnce = true };
        var dispatcher = new ControlledMainThreadDispatcher();
        var fixture = new PresenterFixture(presentationVerifier: verifier, mainThreadDispatcher: dispatcher);
        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(ModalState(Stack("schools", Entry("schools")), new ModalNode("cart", Entry("cart")))),
            Context(new TestPageRoute("cart")));
        var root = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        Page cartPage = Assert.Single(root.Navigation.ModalStack);
        var reconciliation = new TaskCompletionSource<NavigationReconciliation>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Presenter.ReconciliationRequested += (_, args) => reconciliation.TrySetResult(args.Reconciliation);

        // Disappearing lands while the modal is still on screen, so the deferred check queues no drain, and the modal
        // leaves the native stack afterward. The next presentation starts with the dismissal pending, then fails and
        // rolls back.
        fixture.Presenter.ScheduleModalDismissalReconciliation(cartPage);
        dispatcher.RunPendingCallbacks();
        Assert.Same(cartPage, Assert.Single(root.Navigation.ModalStack));
        Assert.False(reconciliation.Task.IsCompleted);
        await root.Navigation.PopModalAsync(animated: false);
        verifier.Fail = true;
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await fixture.Presenter.ApplyAsync(
            new NavigationPlan(ModalState(
                Stack("schools", Entry("schools"), Entry("school-riverside")),
                new ModalNode("cart", Entry("cart")))),
            Context(new TestPageRoute("school-riverside"))));
        Assert.False(verifier.Fail);

        NavigationReconciliation dismissal = await reconciliation.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(NavigationReconciliationSource.ModalDismissed, dismissal.Source);
        Assert.Empty(Assert.IsType<WindowNode>(dismissal.TargetState.ActiveWindow).Modals);
        Assert.Same(root, fixture.Presenter.CurrentPage);
        Assert.Empty(root.Navigation.ModalStack);
        Assert.Equal(1, fixture.Factory.ReleaseCountFor(cartPage));
        await fixture.Presenter.StartShutdown();
    }

    [UIFact]
    public async Task WindowModalPopReconcilesAfterEarlyModalDisappearanceWhileIdle()
    {
        var dispatcher = new ControlledMainThreadDispatcher();
        var fixture = new PresenterFixture(mainThreadDispatcher: dispatcher);
        var window = new Window();
        await fixture.Presenter.AttachWindowAsync(window);
        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(ModalState(Stack("schools", Entry("schools")), new ModalNode("cart", Entry("cart")))),
            Context(new TestPageRoute("cart")));
        Page cartPage = Assert.Single(window.Navigation.ModalStack);
        var reconciliations = new List<NavigationReconciliation>();
        fixture.Presenter.ReconciliationRequested += (_, args) => reconciliations.Add(args.Reconciliation);

        fixture.Presenter.ScheduleModalDismissalReconciliation(cartPage);
        dispatcher.RunPendingCallbacks();

        Assert.Same(cartPage, Assert.Single(window.Navigation.ModalStack));
        Assert.Empty(reconciliations);
        Assert.Equal(0, fixture.Factory.ReleaseCountFor(cartPage));

        await window.Navigation.PopModalAsync(animated: false);
        dispatcher.RunPendingCallbacks();

        var reconciliation = Assert.Single(reconciliations);
        Assert.Equal(NavigationReconciliationSource.ModalDismissed, reconciliation.Source);
        Assert.Empty(Assert.IsType<WindowNode>(reconciliation.TargetState.ActiveWindow).Modals);
        Assert.Equal(1, fixture.Factory.ReleaseCountFor(cartPage));
        await fixture.Presenter.StartShutdown();
    }

    [UIFact]
    public async Task WindowModalPopReconcilesAfterEarlyModalDisappearanceAndAFailedPresentation()
    {
        var verifier = new TogglePresentationVerifier { FailOnce = true };
        var dispatcher = new ControlledMainThreadDispatcher();
        var fixture = new PresenterFixture(presentationVerifier: verifier, mainThreadDispatcher: dispatcher);
        var window = new Window();
        await fixture.Presenter.AttachWindowAsync(window);
        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(ModalState(Stack("schools", Entry("schools")), new ModalNode("cart", Entry("cart")))),
            Context(new TestPageRoute("cart")));
        Page cartPage = Assert.Single(window.Navigation.ModalStack);
        var reconciliations = new List<NavigationReconciliation>();
        fixture.Presenter.ReconciliationRequested += (_, args) => reconciliations.Add(args.Reconciliation);

        // Disappearing fires while the modal is still on the native stack (Android ordering).
        fixture.Presenter.ScheduleModalDismissalReconciliation(cartPage);
        dispatcher.RunPendingCallbacks();
        Assert.Same(cartPage, Assert.Single(window.Navigation.ModalStack));
        Assert.Empty(reconciliations);

        // A presentation fails and rolls back while the dismissal is in flight.
        verifier.Fail = true;
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await fixture.Presenter.ApplyAsync(
            new NavigationPlan(ModalState(
                Stack("schools", Entry("schools"), Entry("school-riverside")),
                new ModalNode("cart", Entry("cart")))),
            Context(new TestPageRoute("school-riverside"))));
        Assert.False(verifier.Fail);
        dispatcher.RunPendingCallbacks();
        Assert.Same(cartPage, Assert.Single(window.Navigation.ModalStack));
        Assert.Empty(reconciliations);

        // The native pop completes and Window.ModalPopped arrives.
        await window.Navigation.PopModalAsync(animated: false);
        dispatcher.RunPendingCallbacks();

        Assert.Empty(window.Navigation.ModalStack);
        var reconciliation = Assert.Single(reconciliations);
        Assert.Equal(NavigationReconciliationSource.ModalDismissed, reconciliation.Source);
        Assert.Empty(Assert.IsType<WindowNode>(reconciliation.TargetState.ActiveWindow).Modals);
        Assert.Equal(1, fixture.Factory.ReleaseCountFor(cartPage));
        await fixture.Presenter.StartShutdown();
    }

    [UIFact]
    public async Task NativeModalDismissalDuringRootBuildIsNotPresentedAgain()
    {
        NavigationPage? root = null;
        Page? cartPage = null;
        PresenterFixture? fixtureRef = null;
        var dismissWhileBuilding = false;
        var fixture = new PresenterFixture(createPage: entry =>
        {
            if (dismissWhileBuilding && entry.Id == "school-riverside")
            {
                dismissWhileBuilding = false;
                Assert.True(root!.Navigation.PopModalAsync(animated: false).IsCompleted);
                fixtureRef!.Presenter.ScheduleModalDismissalReconciliation(cartPage!);
            }

            return new ContentPage { Title = entry.Id };
        });
        fixtureRef = fixture;
        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(ModalState(Stack("schools", Entry("schools")), new ModalNode("cart", Entry("cart")))),
            Context(new TestPageRoute("cart")));
        root = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        cartPage = Assert.Single(root.Navigation.ModalStack);
        var reconciliation = new TaskCompletionSource<NavigationReconciliation>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Presenter.ReconciliationRequested += (_, args) => reconciliation.TrySetResult(args.Reconciliation);

        dismissWhileBuilding = true;
        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(ModalState(
                Stack("schools", Entry("schools"), Entry("school-riverside")),
                new ModalNode("cart", Entry("cart")))),
            Context(new TestPageRoute("school-riverside")));

        Assert.False(dismissWhileBuilding);
        Assert.Empty(root.Navigation.ModalStack);
        Assert.Single(fixture.Factory.CreatedPages, page => page.Title == "cart");
        Assert.Equal(1, fixture.Factory.ReleaseCountFor(cartPage));
        NavigationReconciliation dismissal = await reconciliation.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(NavigationReconciliationSource.ModalDismissed, dismissal.Source);
        WindowNode window = Assert.IsType<WindowNode>(dismissal.TargetState.ActiveWindow);
        Assert.Empty(window.Modals);
        Assert.Equal(
            new[] { "schools", "school-riverside" },
            Assert.IsType<StackNode>(window.Root).Entries.Select(entry => entry.Id));
        await fixture.Presenter.StartShutdown();
    }

    [UIFact]
    public async Task NativeDismissalDuringNewModalCreationKeepsTheNewModal()
    {
        NavigationPage? root = null;
        Page? cartPage = null;
        PresenterFixture? fixtureRef = null;
        var dismissCartDuringCreation = false;
        var updates = new List<(string PageTitle, string EntryId)>();
        var fixture = new PresenterFixture(
            createPage: entry =>
            {
                if (dismissCartDuringCreation && entry.Id == "promo")
                {
                    dismissCartDuringCreation = false;
                    Assert.True(root!.Navigation.PopModalAsync(animated: false).IsCompletedSuccessfully);
                    fixtureRef!.Presenter.ScheduleModalDismissalReconciliation(cartPage!);
                }

                return new ContentPage { Title = entry.Id };
            },
            updatePage: (page, entry, _) => updates.Add((page.Title, entry.Id)));
        fixtureRef = fixture;
        StackNode schools = Stack("schools", Entry("schools"));
        var cart = new ModalNode("cart", Entry("cart"));
        var promo = new ModalNode("promo", Entry("promo"));
        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(ModalState(schools, cart)),
            Context(new TestPageRoute("cart")));
        root = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        cartPage = Assert.Single(root.Navigation.ModalStack);
        var reconciliation = new TaskCompletionSource<NavigationReconciliation>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Presenter.ReconciliationRequested += (_, args) => reconciliation.TrySetResult(args.Reconciliation);

        dismissCartDuringCreation = true;
        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(ModalState(schools, cart, promo)),
            Context(new TestPageRoute("promo")));

        Assert.DoesNotContain(("promo", "cart"), updates);
        Page createdPromo = Assert.Single(fixture.Factory.CreatedPages, page => page.Title == "promo");
        Assert.Same(createdPromo, Assert.Single(root.Navigation.ModalStack));
        Assert.Equal("promo", MauiPresentationMetadata.GetRouteEntryId(createdPromo));
        Assert.Equal(1, fixture.Factory.ReleaseCountFor(cartPage));
        NavigationReconciliation dismissal = await reconciliation.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(NavigationReconciliationSource.ModalDismissed, dismissal.Source);
        WindowNode window = Assert.IsType<WindowNode>(dismissal.TargetState.ActiveWindow);
        Assert.Equal("promo", Assert.Single(window.Modals).Id);
        await fixture.Presenter.StartShutdown();
    }

    [UIFact]
    public async Task NativeDismissalDuringReplacementModalCreationKeepsTheReplacement()
    {
        var fixture = new PresenterFixture();
        try
        {
            StackNode schools = Stack("schools", Entry("schools"));
            var cart = new ModalNode("cart", Entry("cart"));
            var promo = new ModalNode("promo", Entry("promo"));
            NavigationState original = ModalState(schools, cart);
            await fixture.Presenter.ApplyAsync(
                new NavigationPlan(original),
                Context(new TestPageRoute("cart")));
            var root = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
            Page cartPage = Assert.Single(root.Navigation.ModalStack);

            fixture.Factory.BeforeCreatePageAsync = async entry =>
            {
                if (entry.Id != "promo")
                    return;

                fixture.Factory.BeforeCreatePageAsync = null;
                await Task.Yield();
                await DismissModalNativelyAsync(fixture, root, cartPage);
                Assert.Empty(root.Navigation.ModalStack);
            };

            await fixture.Presenter.ApplyAsync(
                new NavigationPlan(ModalState(schools, promo)),
                Context(new TestPageRoute("promo"), original));

            Page createdPromo = Assert.Single(fixture.Factory.CreatedPages, page => page.Title == "promo");
            Assert.Same(createdPromo, Assert.Single(root.Navigation.ModalStack));
            Assert.Equal("promo", MauiPresentationMetadata.GetRouteEntryId(createdPromo));
            Assert.Equal(1, fixture.Factory.ReleaseCountFor(cartPage));
        }
        finally
        {
            await fixture.Presenter.StartShutdown();
        }
    }

    [UIFact]
    public Task NativeModalDismissalDuringRootBuildKeepsReplacementWithSameModalId() =>
        AssertModalReplacementSurvivesNativeDismissalAsync(content: null);

    [UIFact]
    public Task NativeModalDismissalDuringRootBuildKeepsReplacementWithSameModalIdAndNestedContent() =>
        AssertModalReplacementSurvivesNativeDismissalAsync(Stack("cart-stack", Entry("cart-content")));

    [UIFact]
    public async Task NativeDismissalOfReusedModalContentUsesItsUpdatedShellEntry()
    {
        var fixture = new PresenterFixture();
        try
        {
            StackNode rootState = Stack("schools", Entry("schools"));
            StackNode content = Stack("cart-stack", Entry("cart-content"));
            var original = ModalState(rootState, new ModalNode("cart", Entry("old-cart"), content));
            await fixture.Presenter.ApplyAsync(new NavigationPlan(original), Context(new TestPageRoute("old-cart")));
            var root = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
            Page modal = Assert.Single(root.Navigation.ModalStack);

            var target = ModalState(rootState, new ModalNode("cart", Entry("new-cart"), content));
            await fixture.Presenter.ApplyAsync(new NavigationPlan(target), Context(new TestPageRoute("new-cart"), original));
            Assert.Same(modal, Assert.Single(root.Navigation.ModalStack));

            NavigationReconciliation dismissal = await ReconcileAfterNativeMutationAsync(
                fixture.Presenter,
                () => DismissModalNativelyAsync(fixture, root, modal));

            Assert.Same(target, dismissal.BaseState);
            Assert.Equal(NavigationReconciliationSource.ModalDismissed, dismissal.Source);
            Assert.Empty(dismissal.TargetState.ActiveWindow!.Modals);
        }
        finally
        {
            await fixture.Presenter.StartShutdown();
        }
    }

    private static async Task AssertModalReplacementSurvivesNativeDismissalAsync(NavigationNode? content)
    {
        var dispatcher = new ControlledMainThreadDispatcher();
        NavigationPage root = null!;
        Page oldModal = null!;
        PresenterFixture fixture = null!;
        fixture = new PresenterFixture(mainThreadDispatcher: dispatcher, createPage: entry =>
        {
            if (entry.Id == "school-riverside")
            {
                Task<Page> pop = root.Navigation.PopModalAsync(animated: false);
                Assert.True(pop.IsCompletedSuccessfully);
                Assert.Same(oldModal, pop.Result);
                fixture.Presenter.ScheduleModalDismissalReconciliation(oldModal);
            }

            return new ContentPage { Title = entry.Id };
        });

        try
        {
            var original = ModalState(
                Stack("schools", Entry("schools")),
                new ModalNode("cart", Entry("old-cart"), content));
            await fixture.Presenter.ApplyAsync(new NavigationPlan(original), Context(new TestPageRoute("old-cart")));
            root = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
            oldModal = Assert.Single(root.Navigation.ModalStack);
            Page oldRoutePage = oldModal is NavigationPage host ? Assert.Single(host.Navigation.NavigationStack) : oldModal;
            var reconciliations = new List<NavigationReconciliation>();
            fixture.Presenter.ReconciliationRequested += (_, args) => reconciliations.Add(args.Reconciliation);

            var target = ModalState(
                Stack("schools", Entry("schools"), Entry("school-riverside")),
                new ModalNode("cart", Entry("new-cart"), content));
            await fixture.Presenter.ApplyAsync(
                new NavigationPlan(target),
                Context(new TestPageRoute("new-cart"), original));
            dispatcher.RunPendingCallbacks();

            Page replacement = Assert.Single(root.Navigation.ModalStack);
            Assert.NotSame(oldModal, replacement);
            Assert.Empty(reconciliations);
            Assert.Equal(1, fixture.Factory.ReleaseCountFor(oldRoutePage));

            Assert.Same(replacement, await root.Navigation.PopModalAsync(animated: false));
            fixture.Presenter.ScheduleModalDismissalReconciliation(replacement);
            dispatcher.RunPendingCallbacks();

            NavigationReconciliation dismissal = Assert.Single(reconciliations);
            Assert.Same(target, dismissal.BaseState);
            Assert.Equal(NavigationReconciliationSource.ModalDismissed, dismissal.Source);
            Assert.Empty(dismissal.TargetState.ActiveWindow!.Modals);
        }
        finally
        {
            await fixture.Presenter.StartShutdown();
        }
    }

    [UIFact]
    public async Task NativeDismissalOfModalPushedByTheSamePresentationIsFoldedIntoIt()
    {
        var nativeOperations = new CountingNativeNavigationOperations();
        var fixture = new PresenterFixture(nativeOperations: nativeOperations);
        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(ModalState(Stack("schools", Entry("schools")), new ModalNode("cart", Entry("cart")))),
            Context(new TestPageRoute("cart")));
        var root = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        Page cartPage = Assert.Single(root.Navigation.ModalStack);
        var reconciliation = new TaskCompletionSource<NavigationReconciliation>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Presenter.ReconciliationRequested += (_, args) => reconciliation.TrySetResult(args.Reconciliation);
        Page? promoPage = null;
        nativeOperations.AfterModalPush = async (host, page) =>
        {
            nativeOperations.AfterModalPush = null;
            promoPage = page;
            await host.Navigation.PopModalAsync(animated: false);
            fixture.Presenter.ScheduleModalDismissalReconciliation(page);
        };

        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(ModalState(
                Stack("schools", Entry("schools")),
                new ModalNode("cart", Entry("cart")),
                new ModalNode("promo", Entry("promo")))),
            Context(new TestPageRoute("promo")));

        Assert.NotNull(promoPage);
        Assert.Same(cartPage, Assert.Single(root.Navigation.ModalStack));
        Assert.Equal(1, fixture.Factory.ReleaseCountFor(promoPage));
        Assert.Equal(0, fixture.Factory.ReleaseCountFor(cartPage));
        NavigationReconciliation dismissal = await reconciliation.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(NavigationReconciliationSource.ModalDismissed, dismissal.Source);
        Assert.Equal(
            new[] { "cart" },
            Assert.IsType<WindowNode>(dismissal.TargetState.ActiveWindow).Modals.Select(modal => modal.Id));
        await fixture.Presenter.StartShutdown();
    }

    [UIFact]
    public async Task StackPopAndModalDismissalsDuringOnePresentationReconcileOnce()
    {
        var nativeOperations = new CountingNativeNavigationOperations();
        var fixture = new PresenterFixture(nativeOperations: nativeOperations);
        StackNode schools = Stack("schools", Entry("schools"), Entry("school-riverside"), Entry("school-middleton"));
        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(ModalState(schools, new ModalNode("cart", Entry("cart")))),
            Context(new TestPageRoute("cart")));
        var root = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        Page cartPage = Assert.Single(root.Navigation.ModalStack);
        Page middletonPage = root.Navigation.NavigationStack[^1];
        var reconciliations = new List<NavigationReconciliation>();
        var firstReconciliation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Presenter.ReconciliationRequested += (_, args) =>
        {
            reconciliations.Add(args.Reconciliation);
            firstReconciliation.TrySetResult();
        };
        Page? promoPage = null;
        // While the promo push is in flight the user closes both modals, then goes Back on the root stack.
        nativeOperations.AfterModalPush = async (host, page) =>
        {
            nativeOperations.AfterModalPush = null;
            promoPage = page;
            await DismissModalNativelyAsync(fixture, host, page);
            await DismissModalNativelyAsync(fixture, host, cartPage);
            await root.Navigation.PopAsync(animated: false);
        };

        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(ModalState(
                schools,
                new ModalNode("cart", Entry("cart")),
                new ModalNode("promo", Entry("promo")))),
            Context(new TestPageRoute("promo")));

        Assert.Empty(root.Navigation.ModalStack);
        Assert.Equal(
            new[] { "schools", "school-riverside" },
            root.Navigation.NavigationStack.Select(MauiPresentationMetadata.GetRouteEntryId));
        Assert.Equal(1, fixture.Factory.ReleaseCountFor(promoPage!));
        Assert.Equal(1, fixture.Factory.ReleaseCountFor(cartPage));
        Assert.Equal(1, fixture.Factory.ReleaseCountFor(middletonPage));
        await firstReconciliation.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // Give a second, separate reconciliation the chance to arrive; the drain should publish only one.
        await Task.Delay(TimeSpan.FromMilliseconds(250));
        NavigationReconciliation reconciliation = Assert.Single(reconciliations);
        Assert.Equal(NavigationReconciliationSource.ModalDismissed, reconciliation.Source);
        Assert.Equal(new TestPageRoute("school-riverside"), reconciliation.Route);
        WindowNode window = Assert.IsType<WindowNode>(reconciliation.TargetState.ActiveWindow);
        Assert.Empty(window.Modals);
        Assert.Equal(
            new[] { "schools", "school-riverside" },
            Assert.IsType<StackNode>(window.Root).Entries.Select(entry => entry.Id));
        await fixture.Presenter.StartShutdown();
    }

    [UIFact]
    public async Task FoldingOutTheLastModalOfARootlessWindowPresentsNothing()
    {
        var dispatcher = new ControlledMainThreadDispatcher();
        var fixture = new PresenterFixture(mainThreadDispatcher: dispatcher);
        var rootless = new NavigationState(
            [new WindowNode("main", null, [new ModalNode("cart", Entry("cart"))])],
            "main");
        await fixture.Presenter.ApplyAsync(new NavigationPlan(rootless), Context(new TestPageRoute("cart")));
        Page rootHost = Assert.IsType<ContentPage>(fixture.Presenter.CurrentPage);
        Page cartPage = Assert.Single(rootHost.Navigation.ModalStack);
        var reconciliation = new TaskCompletionSource<NavigationReconciliation>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Presenter.ReconciliationRequested += (_, args) => reconciliation.TrySetResult(args.Reconciliation);

        // The dispatcher holds the deferred check, so the next presentation is the first to see the dismissal.
        await rootHost.Navigation.PopModalAsync(animated: false);
        fixture.Presenter.ScheduleModalDismissalReconciliation(cartPage);
        await fixture.Presenter.ApplyAsync(new NavigationPlan(rootless), Context(new TestPageRoute("cart")));

        Assert.Null(fixture.Presenter.CurrentPage);
        Assert.Single(fixture.Factory.CreatedPages, page => page.Title == "cart");
        Assert.Equal(1, fixture.Factory.ReleaseCountFor(cartPage));
        NavigationReconciliation dismissal = await reconciliation.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(NavigationReconciliationSource.ModalDismissed, dismissal.Source);
        Assert.Empty(Assert.IsType<WindowNode>(dismissal.TargetState.ActiveWindow).Modals);
        await fixture.Presenter.StartShutdown();
    }

    [UIFact]
    public async Task NativeStackPopReconcilesToActualRemainingStackEntries()
    {
        var fixture = new PresenterFixture();

        await fixture.Presenter.ApplyAsync(
            Plan(Stack("schools", Entry("schools"), Entry("school-riverside"), Entry("school-middleton"))),
            Context(new TestPageRoute("school-middleton")));

        var navigationPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        var reconciliation = await ReconcileAfterNativeMutationAsync(
            fixture.Presenter,
            async () => await navigationPage.Navigation.PopAsync(animated: false));

        var stack = Assert.IsType<StackNode>(reconciliation.TargetState.ActiveWindow?.Root);
        Assert.Equal(new[] { "schools", "school-riverside" }, stack.Entries.Select(entry => entry.Id));
        Assert.Equal(NavigationReconciliationSource.HostBack, reconciliation.Source);
        Assert.Single(fixture.Factory.ReleasedPages);

        _ = fixture.Presenter.StartShutdown();
    }

    [UIFact]
    public async Task QueuedNativePopReleasesRemovedPageWithoutRestoringRetiredStackTracking()
    {
        var dispatcher = new InterceptingMainThreadDispatcher();
        var fixture = new PresenterFixture(mainThreadDispatcher: dispatcher);
        var presenter = fixture.Presenter;
        NavigationPlan initial = Plan(Stack("schools", Entry("schools"), Entry("details")));
        await presenter.ApplyAsync(initial, Context(new TestPageRoute("details")));

        var oldRoot = Assert.IsType<NavigationPage>(presenter.CurrentPage);
        Page poppedPage = oldRoot.CurrentPage;
        MauiNativeTreeEpoch epoch = NativeTreeEpoch(presenter);
        var reconciliations = new List<NavigationReconciliation>();
        presenter.ReconciliationRequested += (_, args) => reconciliations.Add(args.Reconciliation);

        // The apply owns the lock, but its main-thread callback has yet to suppress native events.
        dispatcher.BeforeNextInvocation = async () =>
            Assert.Same(poppedPage, await oldRoot.Navigation.PopAsync(animated: false));
        NavigationPlan replacement = Plan(Stack("schools", Entry("details"), Entry("schools")));
        await presenter.ApplyAsync(replacement, Context(new TestPageRoute("schools"), initial.TargetState));

        // Drain the cleanup that queued behind the apply before checking tracking and release.
        SemaphoreSlim operationLock = PresentationOperationLock(presenter);
        Assert.True(await operationLock.WaitAsync(TimeSpan.FromSeconds(5)));
        operationLock.Release();

        Assert.Same(epoch, NativeTreeEpoch(presenter));
        Assert.False(epoch.NavigationPageStackIds.ContainsKey(oldRoot));
        Assert.False(epoch.NavigationPageKnownPages.ContainsKey(oldRoot));
        Assert.Equal(1, fixture.Factory.ReleaseCountFor(poppedPage));
        Assert.Empty(reconciliations);
        var newRoot = Assert.IsType<NavigationPage>(presenter.CurrentPage);
        Assert.NotSame(oldRoot, newRoot);
        Assert.Equal(["details", "schools"], newRoot.Navigation.NavigationStack.Select(page => page.Title));
        await presenter.StartShutdown();
    }

    [UIFact]
    public async Task NativeStackPopDuringRoutePageCreationDoesNotUpdateTheNewPage()
    {
        var fixture = new PresenterFixture();
        try
        {
            NavigationPlan original = Plan(Stack("schools", Entry("schools"), Entry("school-riverside")));
            await fixture.Presenter.ApplyAsync(original, Context(new TestPageRoute("school-riverside")));
            var root = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
            Page riversidePage = root.Navigation.NavigationStack[^1];
            var reconciled = new TaskCompletionSource<NavigationReconciliation>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Presenter.ReconciliationRequested += (_, args) => reconciled.TrySetResult(args.Reconciliation);

            fixture.Factory.BeforeCreatePageAsync = async entry =>
            {
                if (entry.Id != "school-middleton")
                    return;

                fixture.Factory.BeforeCreatePageAsync = null;
                await Task.Yield();
                Assert.Same(riversidePage, await root.Navigation.PopAsync(animated: false));
            };

            await fixture.Presenter.ApplyAsync(
                Plan(Stack("schools", Entry("schools"), Entry("school-riverside"), Entry("school-middleton"))),
                Context(new TestPageRoute("school-middleton"), original.TargetState));

            Page middletonPage = Assert.Single(fixture.Factory.CreatedPages, page => page.Title == "school-middleton");
            Assert.Equal(0, fixture.Factory.UpdateCountFor(middletonPage));
            Assert.Equal("schools", MauiPresentationMetadata.GetRouteEntryId(Assert.Single(root.Navigation.NavigationStack)));
            Assert.Equal(1, fixture.Factory.ReleaseCountFor(riversidePage));
            Assert.Equal(1, fixture.Factory.ReleaseCountFor(middletonPage));
            NavigationReconciliation reconciliation = await reconciled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(NavigationReconciliationSource.HostBack, reconciliation.Source);
            var stack = Assert.IsType<StackNode>(reconciliation.TargetState.ActiveWindow?.Root);
            Assert.Equal("schools", Assert.Single(stack.Entries).Id);
        }
        finally
        {
            await fixture.Presenter.StartShutdown();
        }
    }

    [UIFact]
    public async Task NativeStackPopsChainReconciliationBaseStates()
    {
        var fixture = new PresenterFixture();
        NavigationPlan plan = Plan(Stack("schools", Entry("schools"), Entry("school-riverside"), Entry("school-middleton")));

        await fixture.Presenter.ApplyAsync(plan, Context(new TestPageRoute("school-middleton")));

        var navigationPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        var first = await ReconcileAfterNativeMutationAsync(
            fixture.Presenter,
            async () => await navigationPage.Navigation.PopAsync(animated: false));
        var second = await ReconcileAfterNativeMutationAsync(
            fixture.Presenter,
            async () => await navigationPage.Navigation.PopAsync(animated: false));

        Assert.Same(plan.TargetState, first.BaseState);
        Assert.Same(first.TargetState, second.BaseState);
        var stack = Assert.IsType<StackNode>(second.TargetState.ActiveWindow?.Root);
        Assert.Equal(new[] { "schools" }, stack.Entries.Select(entry => entry.Id));

        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task RouteOwnedPresentationPagePushesWithoutChangingLogicalState()
    {
        var fixture = new PresenterFixture();
        NavigationReconciliation? reconciliation = null;
        fixture.Presenter.ReconciliationRequested += (_, args) => reconciliation = args.Reconciliation;
        var state = Plan(Stack("home", Entry("home"), Entry("create")));

        await fixture.Presenter.ApplyAsync(state, Context(new TestPageRoute("create")));

        var navigationPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        var ownerPage = navigationPage.Navigation.NavigationStack[^1];
        var bindingContext = new object();
        ownerPage.BindingContext = bindingContext;

        await fixture.Presenter.PushAsync<TestPresentationPage>(
            "setting",
            new MauiRoutePresentationPageOptions { Animated = false });

        var presentationPage = Assert.IsType<TestPresentationPage>(navigationPage.Navigation.NavigationStack[^1]);
        Assert.Null(MauiPresentationMetadata.GetRouteEntryId(presentationPage));
        Assert.Equal("create", MauiPresentationMetadata.GetPresentationOwnerRouteEntryId(presentationPage));
        Assert.Equal("setting", MauiPresentationMetadata.GetPresentationPageKey(presentationPage));
        Assert.Same(bindingContext, presentationPage.BindingContext);
        Assert.Null(reconciliation);
        Assert.Single(fixture.Factory.CreatedPresentationPages);

        _ = fixture.Presenter.StartShutdown();
    }

    [UIFact]
    public async Task NativeModalDismissalDuringPresentationPagePushIsReconciled()
    {
        var nativeOperations = new CountingNativeNavigationOperations();
        var fixture = new PresenterFixture(nativeOperations: nativeOperations);
        (NavigationPage root, Page sheetPage, Page sheetRoutePage) = await PresentSheetModalAsync(fixture);
        var reconciliation = new TaskCompletionSource<NavigationReconciliation>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Presenter.ReconciliationRequested += (_, args) => reconciliation.TrySetResult(args.Reconciliation);
        nativeOperations.AfterStackChange = () => DismissModalNativelyAsync(fixture, root, sheetPage);

        await fixture.Presenter.PushAsync<TestPresentationPage>(
            "setting",
            new MauiRoutePresentationPageOptions { Animated = false });

        Assert.Empty(root.Navigation.ModalStack);
        Assert.Equal(1, fixture.Factory.ReleaseCountFor(sheetRoutePage));
        Assert.Single(fixture.Factory.ReleasedPresentationPages);
        await AssertSheetDismissalReconciledAsync(reconciliation.Task);
        await fixture.Presenter.StartShutdown();
    }

    [UIFact]
    public async Task NativeModalDismissalDuringPresentationPagePopIsReconciled()
    {
        var nativeOperations = new CountingNativeNavigationOperations();
        var fixture = new PresenterFixture(nativeOperations: nativeOperations);
        (NavigationPage root, Page sheetPage, Page sheetRoutePage) = await PresentSheetModalAsync(fixture);
        await fixture.Presenter.PushAsync<TestPresentationPage>(
            "setting",
            new MauiRoutePresentationPageOptions { Animated = false });
        Page presentationPage = Assert.Single(fixture.Factory.CreatedPresentationPages);
        var reconciliation = new TaskCompletionSource<NavigationReconciliation>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Presenter.ReconciliationRequested += (_, args) => reconciliation.TrySetResult(args.Reconciliation);
        nativeOperations.AfterStackChange = () => DismissModalNativelyAsync(fixture, root, sheetPage);

        Assert.True(await fixture.Presenter.PopAsync(animated: false));

        Assert.Empty(root.Navigation.ModalStack);
        Assert.Equal(1, fixture.Factory.ReleaseCountFor(sheetRoutePage));
        Assert.Equal(1, fixture.Factory.ReleaseCountFor(presentationPage));
        await AssertSheetDismissalReconciledAsync(reconciliation.Task);
        await fixture.Presenter.StartShutdown();
    }

    private static async Task<(NavigationPage Root, Page SheetPage, Page SheetRoutePage)> PresentSheetModalAsync(
        PresenterFixture fixture)
    {
        var state = ModalState(
            Stack("home", Entry("home")),
            new ModalNode("sheet", Entry("sheet-modal"), Stack("sheet-stack", Entry("sheet"))));
        await fixture.Presenter.ApplyAsync(new NavigationPlan(state), Context(new TestPageRoute("sheet")));
        var root = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        var sheetPage = Assert.IsType<NavigationPage>(Assert.Single(root.Navigation.ModalStack));
        return (root, sheetPage, Assert.Single(sheetPage.Navigation.NavigationStack));
    }

    // Stands in for an iOS page-sheet swipe or Android Back landing while the presenter is mid-operation.
    private static async Task DismissModalNativelyAsync(PresenterFixture fixture, Page host, Page modalPage)
    {
        await host.Navigation.PopModalAsync(animated: false);
        fixture.Presenter.ScheduleModalDismissalReconciliation(modalPage);
    }

    private static async Task AssertSheetDismissalReconciledAsync(Task<NavigationReconciliation> reconciliation)
    {
        NavigationReconciliation dismissal = await reconciliation.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(NavigationReconciliationSource.ModalDismissed, dismissal.Source);
        WindowNode window = Assert.IsType<WindowNode>(dismissal.TargetState.ActiveWindow);
        Assert.Empty(window.Modals);
        Assert.Equal(new[] { "home" }, Assert.IsType<StackNode>(window.Root).Entries.Select(entry => entry.Id));
    }

    [Fact]
    public Task RejectedPresentationNavigationContainerPreservesBindingContextAndDisposesScope() =>
        AssertRejectedPresentationContainerPreservesBindingContextAndDisposesScopeAsync(new NavigationPage());

    [Fact]
    public Task RejectedPresentationShellPreservesBindingContextAndDisposesScope() =>
        AssertRejectedPresentationContainerPreservesBindingContextAndDisposesScopeAsync(new RejectedPresentationShell());

    private static async Task AssertRejectedPresentationContainerPreservesBindingContextAndDisposesScopeAsync<TPage>(
        TPage detachedContainer)
        where TPage : Page
    {
        var services = new ServiceCollection();
        services.AddScoped<PresentationScopeMarker>();
        var originalBindingContext = new object();
        detachedContainer.BindingContext = originalBindingContext;
        PresentationScopeMarker? scopeMarker = null;
        services.AddTransient<TPage>(serviceProvider =>
        {
            scopeMarker = serviceProvider.GetRequiredService<PresentationScopeMarker>();
            return detachedContainer;
        });
        using var provider = services.BuildServiceProvider();
        var options = new MauiRoutePresentationOptions { UseScopedPages = true };
        options.Pages.MapPage<TestPageRoute>((_, _) => new ContentPage());
        var presenter = new MauiNavigationPresenter(
            TestEntryLeases.Factory(provider, options),
            presentationOptions: options);

        await presenter.ApplyAsync(
            Plan(Stack("home", Entry("home"), Entry("create"))),
            Context(new TestPageRoute("create")));
        var navigationPage = Assert.IsType<NavigationPage>(presenter.CurrentPage);
        var originalStack = navigationPage.Navigation.NavigationStack.ToArray();
        originalStack[^1].BindingContext = new object();
        Assert.Null(detachedContainer.Parent);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            presenter.PushAsync<TPage>(
                "invalid",
                new MauiRoutePresentationPageOptions
                {
                    Animated = false,
                    InheritBindingContext = true
                }).AsTask());

        Assert.Contains("cannot be a navigation container", exception.Message, StringComparison.Ordinal);
        Assert.Same(originalBindingContext, detachedContainer.BindingContext);
        Assert.Null(detachedContainer.Parent);
        Assert.NotNull(scopeMarker);
        Assert.Equal(1, scopeMarker.DisposeCount);
        Assert.Equal(originalStack, navigationPage.Navigation.NavigationStack.ToArray());

        _ = presenter.StartShutdown();
        Assert.Equal(1, scopeMarker.DisposeCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectedAttachedPresentationPageDisposesItsScopeAndPreservesItsTreeAndBindingContext(
        bool inheritBindingContext)
    {
        var services = new ServiceCollection();
        services.AddScoped<PresentationScopeMarker>();
        var originalBindingContext = new object();
        RejectedAttachedPresentationPage? createdPage = null;
        NavigationPage? externalNavigationPage = null;
        services.AddTransient<RejectedAttachedPresentationPage>(serviceProvider =>
        {
            var page = new RejectedAttachedPresentationPage(
                serviceProvider.GetRequiredService<PresentationScopeMarker>())
            {
                BindingContext = originalBindingContext
            };
            createdPage = page;
            externalNavigationPage = new NavigationPage(page);
            return page;
        });
        using var provider = services.BuildServiceProvider();
        var options = new MauiRoutePresentationOptions { UseScopedPages = true };
        options.Pages.MapPage<TestPageRoute>((_, _) => new ContentPage());
        var presenter = new MauiNavigationPresenter(
            TestEntryLeases.Factory(provider, options),
            presentationOptions: options);

        await presenter.ApplyAsync(
            Plan(Stack("home", Entry("home"), Entry("create"))),
            Context(new TestPageRoute("create")));

        var navigationPage = Assert.IsType<NavigationPage>(presenter.CurrentPage);
        var originalStack = navigationPage.Navigation.NavigationStack.ToArray();
        originalStack[^1].BindingContext = new object();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            presenter.PushAsync<RejectedAttachedPresentationPage>(
                "invalid",
                new MauiRoutePresentationPageOptions
                {
                    Animated = false,
                    InheritBindingContext = inheritBindingContext
                }).AsTask());

        var page = Assert.IsType<RejectedAttachedPresentationPage>(createdPage);
        var externalOwner = Assert.IsType<NavigationPage>(externalNavigationPage);
        Assert.Contains("already attached to a visual tree", exception.Message, StringComparison.Ordinal);
        Assert.Equal(1, page.Marker.DisposeCount);
        Assert.Same(originalBindingContext, page.BindingContext);
        Assert.Same(externalOwner, page.Parent);
        Assert.Same(page, Assert.Single(externalOwner.Navigation.NavigationStack));
        Assert.Equal(originalStack, navigationPage.Navigation.NavigationStack.ToArray());

        _ = presenter.StartShutdown();
        Assert.Equal(1, page.Marker.DisposeCount);
    }

    [UIFact]
    public async Task NativePopOfRouteOwnedPageDoesNotReconcileLogicalState()
    {
        var fixture = new PresenterFixture();
        NavigationReconciliation? reconciliation = null;
        fixture.Presenter.ReconciliationRequested += (_, args) => reconciliation = args.Reconciliation;

        await fixture.Presenter.ApplyAsync(
            Plan(Stack("home", Entry("home"), Entry("create"))),
            Context(new TestPageRoute("create")));
        await fixture.Presenter.PushAsync<TestPresentationPage>(
            "setting",
            new MauiRoutePresentationPageOptions { Animated = false });

        var navigationPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        var presentationPage = navigationPage.Navigation.NavigationStack[^1];
        await ReleasePresentationPageAfterNativeMutationAsync(
            fixture.Factory,
            presentationPage,
            async () => await navigationPage.Navigation.PopAsync(animated: false));

        Assert.Null(reconciliation);
        Assert.Equal(new[] { "home", "create" },
            navigationPage.Navigation.NavigationStack.Select(MauiPresentationMetadata.GetRouteEntryId));
        Assert.Contains(presentationPage, fixture.Factory.ReleasedPresentationPages);

        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task LogicalRouteAboveOwnerPreservesOwnedPresentationSegment()
    {
        var fixture = new PresenterFixture();
        var createState = Plan(Stack("home", Entry("home"), Entry("create")));
        var coveredState = Plan(Stack("home", Entry("home"), Entry("create"), Entry("detail")));

        await fixture.Presenter.ApplyAsync(createState, Context(new TestPageRoute("create")));
        await fixture.Presenter.PushAsync<TestPresentationPage>(
            "setting",
            new MauiRoutePresentationPageOptions { Animated = false });

        var navigationPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        var settingPage = navigationPage.Navigation.NavigationStack[^1];

        await fixture.Presenter.ApplyAsync(
            coveredState,
            Context(new TestPageRoute("detail"), createState.TargetState));

        Assert.Equal(4, navigationPage.Navigation.NavigationStack.Count);
        Assert.Same(settingPage, navigationPage.Navigation.NavigationStack[2]);
        Assert.Equal("detail", MauiPresentationMetadata.GetRouteEntryId(navigationPage.Navigation.NavigationStack[3]));

        await fixture.Presenter.ApplyAsync(
            createState,
            Context(new TestPageRoute("create"), coveredState.TargetState));

        Assert.Equal(3, navigationPage.Navigation.NavigationStack.Count);
        Assert.Same(settingPage, navigationPage.Navigation.NavigationStack[^1]);
        Assert.DoesNotContain(settingPage, fixture.Factory.ReleasedPresentationPages);

        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task RemovingOwnerRouteReleasesItsPresentationPages()
    {
        var fixture = new PresenterFixture();
        var createState = Plan(Stack("home", Entry("home"), Entry("create")));

        await fixture.Presenter.ApplyAsync(createState, Context(new TestPageRoute("create")));
        await fixture.Presenter.PushAsync<TestPresentationPage>(
            "setting",
            new MauiRoutePresentationPageOptions { Animated = false });

        var navigationPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        var settingPage = navigationPage.Navigation.NavigationStack[^1];

        await fixture.Presenter.ApplyAsync(
            Plan(Stack("home", Entry("home"))),
            Context(new TestPageRoute("home"), createState.TargetState));

        Assert.Single(navigationPage.Navigation.NavigationStack);
        Assert.Contains(settingPage, fixture.Factory.ReleasedPresentationPages);

        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task PresentationKeysAreIdempotentAtTopAndUniqueWithinOwnerSegment()
    {
        var fixture = new PresenterFixture();

        await fixture.Presenter.ApplyAsync(
            Plan(Stack("home", Entry("home"), Entry("create"))),
            Context(new TestPageRoute("create")));

        var options = new MauiRoutePresentationPageOptions { Animated = false };
        await fixture.Presenter.PushAsync<TestPresentationPage>("setting", options);
        await fixture.Presenter.PushAsync<TestPresentationPage>("setting", options);
        Assert.Single(fixture.Factory.CreatedPresentationPages);

        await fixture.Presenter.PushAsync<TestPresentationPage>("vibe", options);
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Presenter.PushAsync<TestPresentationPage>("setting", options).AsTask());

        Assert.Contains("already exists below the top", exception.Message, StringComparison.Ordinal);
        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task PresentationNavigatorPopStopsAtLogicalRoutePage()
    {
        var fixture = new PresenterFixture();

        await fixture.Presenter.ApplyAsync(
            Plan(Stack("home", Entry("home"), Entry("create"))),
            Context(new TestPageRoute("create")));
        await fixture.Presenter.PushAsync<TestPresentationPage>(
            "setting",
            new MauiRoutePresentationPageOptions { Animated = false });

        Assert.True(await fixture.Presenter.PopAsync(animated: false));
        Assert.False(await fixture.Presenter.PopAsync(animated: false));

        _ = fixture.Presenter.StartShutdown();
    }

    [UIFact]
    public async Task NativeStackPopToRootReconcilesToActualRootEntry()
    {
        var fixture = new PresenterFixture();

        await fixture.Presenter.ApplyAsync(
            Plan(Stack("schools", Entry("schools"), Entry("school-riverside"), Entry("school-middleton"))),
            Context(new TestPageRoute("school-middleton")));

        var navigationPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        var reconciliation = await ReconcileAfterNativeMutationAsync(
            fixture.Presenter,
            async () => await navigationPage.Navigation.PopToRootAsync(animated: false));

        var stack = Assert.IsType<StackNode>(reconciliation.TargetState.ActiveWindow?.Root);
        Assert.Equal(new[] { "schools" }, stack.Entries.Select(entry => entry.Id));
        Assert.Equal(NavigationReconciliationSource.HostBack, reconciliation.Source);
        Assert.Equal(2, fixture.Factory.ReleasedPages.Count);

        _ = fixture.Presenter.StartShutdown();
    }

    [UIFact]
    public async Task NativeStackPopInsideModalContentReconcilesOwningModalState()
    {
        var fixture = new PresenterFixture();

        await fixture.Presenter.ApplyAsync(
            Plan(
                new WindowNode(
                    "main",
                    Stack("schools", Entry("schools")),
                    new[]
                    {
                        new ModalNode(
                            "cart-modal",
                            new RouteEntry("cart-modal-route", new TestPageRoute("cart-shell")),
                            Stack("cart-stack", Entry("cart"), Entry("cart-detail"), Entry("cart-receipt")))
                    })),
            Context(new TestPageRoute("cart-receipt")));

        var rootNavigationPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        var modalNavigationPage = Assert.IsType<NavigationPage>(Assert.Single(rootNavigationPage.Navigation.ModalStack));
        var reconciliation = await ReconcileAfterNativeMutationAsync(
            fixture.Presenter,
            async () => await modalNavigationPage.Navigation.PopAsync(animated: false));

        var modal = Assert.Single(reconciliation.TargetState.ActiveWindow?.Modals ?? []);
        var stack = Assert.IsType<StackNode>(modal.Content);
        Assert.Equal(new[] { "cart", "cart-detail" }, stack.Entries.Select(entry => entry.Id));
        Assert.Equal(new TestPageRoute("cart-detail"), reconciliation.Route);
        Assert.Equal(NavigationReconciliationSource.HostBack, reconciliation.Source);
        Assert.IsType<StackNode>(reconciliation.TargetState.ActiveWindow?.Root);

        _ = fixture.Presenter.StartShutdown();
    }

    [UIFact]
    public async Task NativeStackPopInsideNestedModalContentReconcilesToVisibleNestedRoute()
    {
        var fixture = new PresenterFixture();

        await fixture.Presenter.ApplyAsync(
            Plan(
                new WindowNode(
                    "main",
                    Stack("schools", Entry("schools")),
                    new[]
                    {
                        new ModalNode(
                            "outer-modal",
                            new RouteEntry("outer-modal-route", new TestPageRoute("outer-shell")),
                            new ModalNode(
                                "inner-modal",
                                new RouteEntry("inner-modal-route", new TestPageRoute("inner-shell")),
                                Stack("inner-stack", Entry("inner-root"), Entry("inner-detail"))))
                    })),
            Context(new TestPageRoute("inner-detail")));

        var rootNavigationPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        var modalNavigationPage = Assert.IsType<NavigationPage>(Assert.Single(rootNavigationPage.Navigation.ModalStack));
        var reconciliation = await ReconcileAfterNativeMutationAsync(
            fixture.Presenter,
            async () => await modalNavigationPage.Navigation.PopAsync(animated: false));

        var outerModal = Assert.Single(reconciliation.TargetState.ActiveWindow?.Modals ?? []);
        var innerModal = Assert.IsType<ModalNode>(outerModal.Content);
        var stack = Assert.IsType<StackNode>(innerModal.Content);
        Assert.Equal(new[] { "inner-root" }, stack.Entries.Select(entry => entry.Id));
        Assert.Equal(new TestPageRoute("inner-root"), reconciliation.Route);
        Assert.Equal(NavigationReconciliationSource.HostBack, reconciliation.Source);

        _ = fixture.Presenter.StartShutdown();
    }

    [UIFact]
    public async Task NativeStackPopInsideRootModalContentReconcilesToVisibleRoute()
    {
        var fixture = new PresenterFixture();

        await fixture.Presenter.ApplyAsync(
            Plan(
                new WindowNode(
                    "main",
                    new ModalNode(
                        "root-modal",
                        new RouteEntry("root-modal-route", new TestPageRoute("root-shell")),
                        Stack("root-modal-stack", Entry("root"), Entry("detail"))))),
            Context(new TestPageRoute("detail")));

        var navigationPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        var reconciliation = await ReconcileAfterNativeMutationAsync(
            fixture.Presenter,
            async () => await navigationPage.Navigation.PopAsync(animated: false));

        var rootModal = Assert.IsType<ModalNode>(reconciliation.TargetState.ActiveWindow?.Root);
        var stack = Assert.IsType<StackNode>(rootModal.Content);
        Assert.Equal(new[] { "root" }, stack.Entries.Select(entry => entry.Id));
        Assert.Equal(new TestPageRoute("root"), reconciliation.Route);
        Assert.Equal(NavigationReconciliationSource.HostBack, reconciliation.Source);

        _ = fixture.Presenter.StartShutdown();
    }

    [UIFact]
    public async Task NativeStackPopInsideRootlessModalContentReconcilesOwningModalState()
    {
        var nativeOperations = new CountingNativeNavigationOperations();
        var fixture = new PresenterFixture(nativeOperations: nativeOperations);
        var initialState = new NavigationState(
            new[]
            {
                new WindowNode(
                    "main",
                    null,
                    new[]
                    {
                        new ModalNode(
                            "login-modal",
                            new RouteEntry("login-modal-route", new TestPageRoute("login-shell")),
                            Stack("login-stack", Entry("login"), Entry("challenge")))
                    })
            },
            "main");
        var reconciliations = new List<NavigationReconciliation>();
        fixture.Presenter.ReconciliationRequested += (_, args) => reconciliations.Add(args.Reconciliation);

        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(initialState),
            Context(new TestPageRoute("challenge")));

        var rootHost = Assert.IsType<ContentPage>(fixture.Presenter.CurrentPage);
        var modalNavigationPage = Assert.IsType<NavigationPage>(Assert.Single(rootHost.Navigation.ModalStack));
        var loginPage = modalNavigationPage.Navigation.NavigationStack[0];
        var challengePage = modalNavigationPage.Navigation.NavigationStack[1];
        var createdPageCount = fixture.Factory.CreatedPages.Count;
        var stackPushCount = nativeOperations.StackPushCount;
        var modalPushCount = nativeOperations.ModalPushCount;

        var reconciliation = await ReconcileAfterNativeMutationAsync(
            fixture.Presenter,
            async () => await modalNavigationPage.Navigation.PopAsync(animated: false));

        Assert.Same(reconciliation, Assert.Single(reconciliations));
        Assert.Equal(NavigationReconciliationSource.HostBack, reconciliation.Source);
        Assert.Equal(new TestPageRoute("login"), reconciliation.Route);
        var updatedWindow = Assert.IsType<WindowNode>(reconciliation.TargetState.ActiveWindow);
        Assert.Null(updatedWindow.Root);
        var updatedModal = Assert.Single(updatedWindow.Modals);
        Assert.Equal("login-modal", updatedModal.Id);
        var updatedStack = Assert.IsType<StackNode>(updatedModal.Content);
        Assert.Equal(new[] { "login" }, updatedStack.Entries.Select(entry => entry.Id));
        Assert.Same(modalNavigationPage, Assert.Single(rootHost.Navigation.ModalStack));
        Assert.Same(loginPage, Assert.Single(modalNavigationPage.Navigation.NavigationStack));
        Assert.Equal(1, fixture.Factory.ReleaseCountFor(challengePage));

        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(reconciliation.TargetState),
            Context(new TestPageRoute("login"), reconciliation.TargetState));

        Assert.Equal(createdPageCount, fixture.Factory.CreatedPages.Count);
        Assert.Equal(stackPushCount, nativeOperations.StackPushCount);
        Assert.Equal(modalPushCount, nativeOperations.ModalPushCount);
        Assert.Same(rootHost, fixture.Presenter.CurrentPage);
        Assert.Same(modalNavigationPage, Assert.Single(rootHost.Navigation.ModalStack));
        Assert.Same(loginPage, Assert.Single(modalNavigationPage.Navigation.NavigationStack));
        Assert.Single(reconciliations);

        await fixture.Presenter.StartShutdown();

        Assert.Equal(1, fixture.Factory.ReleaseCountFor(rootHost));
        Assert.Equal(1, fixture.Factory.ReleaseCountFor(loginPage));
        Assert.Equal(1, fixture.Factory.ReleaseCountFor(challengePage));
        Assert.Equal(3, fixture.Factory.ReleasedPages.Count);
        Assert.Single(reconciliations);
    }

    [Fact]
    public async Task ModalRemovalReleasesDismissedModalPage()
    {
        var fixture = new PresenterFixture();
        var root = Stack("schools", Entry("schools"));
        var stateWithModal = new NavigationState(
            new[] { new WindowNode("main", root, new[] { new ModalNode("cart-modal", Entry("cart-modal")) }) },
            "main");
        var stateWithoutModal = new NavigationState(
            new[] { new WindowNode("main", root) },
            "main");

        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(stateWithModal),
            Context(new TestPageRoute("cart-modal")));

        var navigationPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        var modalPage = Assert.Single(navigationPage.Navigation.ModalStack);
        Assert.True(fixture.Presenter.IsModalPresented(modalPage));

        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(stateWithoutModal),
            Context(new TestPageRoute("schools"), stateWithModal));

        Assert.Empty(navigationPage.Navigation.ModalStack);
        Assert.False(fixture.Presenter.IsModalPresented(modalPage));
        Assert.Equal(1, fixture.Factory.ReleaseCountFor(modalPage));

        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task BranchRootNavigationFromDeepBranchKeepsTabbedHost()
    {
        var fixture = new PresenterFixture();
        var initialRoot = StoreBranchHost("catalog");
        var initialState = new NavigationState(
            new[] { new WindowNode("main", initialRoot) },
            "main");
        var updatedState = new NavigationState(
            new[] { new WindowNode("main", StoreBranchHost("home")) },
            "main");

        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(initialState),
            Context(new TestPageRoute("product")));

        var tabbedPage = Assert.IsType<TabbedPage>(fixture.Presenter.CurrentPage);
        var homeBranchPage = Assert.IsType<NavigationPage>(tabbedPage.Children[0]);
        var catalogBranchPage = Assert.IsType<NavigationPage>(tabbedPage.Children[1]);
        Assert.Same(catalogBranchPage, tabbedPage.CurrentPage);
        Assert.Equal(new[] { "catalog", "product" }, catalogBranchPage.Navigation.NavigationStack.Select(static page => page.Title).ToArray());

        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(updatedState),
            Context(new TestPageRoute("home"), initialState));

        var updatedTabbedPage = Assert.IsType<TabbedPage>(fixture.Presenter.CurrentPage);
        Assert.Same(tabbedPage, updatedTabbedPage);
        Assert.Same(homeBranchPage, updatedTabbedPage.CurrentPage);
        Assert.Equal(new[] { "home" }, homeBranchPage.Navigation.NavigationStack.Select(static page => page.Title).ToArray());
        Assert.Equal(new[] { "catalog", "product" }, catalogBranchPage.Navigation.NavigationStack.Select(static page => page.Title).ToArray());
        Assert.Equal(3, fixture.Factory.CreatedPages.Count);
        Assert.Empty(fixture.Factory.ReleasedPages);

        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public async Task BranchRootNavigationWithNoTargetModalsDismissesModalAndKeepsTabbedHost()
    {
        var fixture = new PresenterFixture();
        var stateWithModal = new NavigationState(
            new[]
            {
                new WindowNode(
                    "main",
                    StoreBranchHost("catalog"),
                    new[] { new ModalNode("cart-modal", Entry("cart-modal")) })
            },
            "main");
        var stateWithoutModal = new NavigationState(
            new[] { new WindowNode("main", StoreBranchHost("home")) },
            "main");

        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(stateWithModal),
            Context(new TestPageRoute("cart-modal")));

        var tabbedPage = Assert.IsType<TabbedPage>(fixture.Presenter.CurrentPage);
        var modalPage = Assert.Single(tabbedPage.Navigation.ModalStack);
        Assert.True(fixture.Presenter.IsModalPresented(modalPage));

        await fixture.Presenter.ApplyAsync(
            new NavigationPlan(stateWithoutModal),
            Context(new TestPageRoute("home"), stateWithModal));

        var updatedTabbedPage = Assert.IsType<TabbedPage>(fixture.Presenter.CurrentPage);
        Assert.Same(tabbedPage, updatedTabbedPage);
        Assert.Empty(tabbedPage.Navigation.ModalStack);
        Assert.False(fixture.Presenter.IsModalPresented(modalPage));
        Assert.Equal(1, fixture.Factory.ReleaseCountFor(modalPage));
        var selectedBranch = Assert.IsType<NavigationPage>(updatedTabbedPage.CurrentPage);
        Assert.Equal("home", Assert.Single(selectedBranch.Navigation.NavigationStack).Title);

        _ = fixture.Presenter.StartShutdown();
    }

    [UIFact]
    public async Task NativeTabSelectionReconcilesSelectedBranch()
    {
        var fixture = new PresenterFixture();

        var branchHost = new BranchHostNode(
            "store-branchHost",
            new[]
            {
                new NavigationBranch("home", "Home", Stack("home-stack", Entry("home"))),
                new NavigationBranch("catalog", "Catalog", Stack("catalog-stack", Entry("catalog")))
            },
            "home",
            "home");

        await fixture.Presenter.ApplyAsync(
            Plan(branchHost),
            Context(new TestPageRoute("home")));

        var tabbedPage = Assert.IsType<TabbedPage>(fixture.Presenter.CurrentPage);
        var reconciliation = await ReconcileAfterNativeMutationAsync(
            fixture.Presenter,
            () =>
            {
                tabbedPage.CurrentPage = tabbedPage.Children[1];
                return Task.CompletedTask;
            });

        var updatedBranchHost = Assert.IsType<BranchHostNode>(reconciliation.TargetState.ActiveWindow?.Root);
        Assert.Equal("catalog", updatedBranchHost.SelectedBranchId);
        Assert.Equal(NavigationReconciliationSource.BranchChanged, reconciliation.Source);

        _ = fixture.Presenter.StartShutdown();
    }

    [UIFact]
    public async Task NativeTabSelectionInsideModalContentReconcilesSelectedBranch()
    {
        var fixture = new PresenterFixture();

        var modalBranchHost = new BranchHostNode(
            "cart-branchHost",
            new[]
            {
                new NavigationBranch("home", "Home", Stack("home-stack", Entry("home"))),
                new NavigationBranch("catalog", "Catalog", Stack("catalog-stack", Entry("catalog")))
            },
            "home",
            "home");

        await fixture.Presenter.ApplyAsync(
            Plan(
                new WindowNode(
                    "main",
                    Stack("schools", Entry("schools")),
                    new[]
                    {
                        new ModalNode(
                            "cart-modal",
                            new RouteEntry("cart-modal-route", new TestPageRoute("cart-shell")),
                            modalBranchHost)
                    })),
            Context(new TestPageRoute("home")));

        var rootNavigationPage = Assert.IsType<NavigationPage>(fixture.Presenter.CurrentPage);
        var modalTabbedPage = Assert.IsType<TabbedPage>(Assert.Single(rootNavigationPage.Navigation.ModalStack));
        var reconciliation = await ReconcileAfterNativeMutationAsync(
            fixture.Presenter,
            () =>
            {
                modalTabbedPage.CurrentPage = modalTabbedPage.Children[1];
                return Task.CompletedTask;
            });

        var modal = Assert.Single(reconciliation.TargetState.ActiveWindow?.Modals ?? []);
        var updatedBranchHost = Assert.IsType<BranchHostNode>(modal.Content);
        Assert.Equal("catalog", updatedBranchHost.SelectedBranchId);
        var activeWindow = Assert.IsType<WindowNode>(reconciliation.TargetState.ActiveWindow);
        Assert.IsType<StackNode>(activeWindow.Root);
        Assert.Equal(NavigationReconciliationSource.BranchChanged, reconciliation.Source);

        _ = fixture.Presenter.StartShutdown();
    }

    [Fact]
    public void AddAppNavRegistersPresentationStateWithBlessedRuntime()
    {
        var services = new ServiceCollection();
        services.AddAppNav<ThrowingPlanner>(
            RouteTable.Create(routes => routes.MapRoute<TestPageRoute>("/tests/{name}")),
            pages => pages.MapPage<TestPageRoute>((_, _) => new ContentPage()));

        using var provider = services.BuildServiceProvider();
        var presenter = provider.GetRequiredService<MauiNavigationPresenter>();
        var navigator = provider.GetRequiredService<IRouterNavigator>();
        var presentationState = provider.GetRequiredService<IMauiPresentationState>();

        Assert.IsAssignableFrom<IAppNavRuntime>(navigator);
        Assert.Same(presenter, presentationState);
    }

    private static NavigationPresentationContext Context(
        AppRoute route,
        NavigationState? currentState = null)
    {
        return new NavigationPresentationContext(
            RouterNavigationRequest.FromRoute(route, NavigationRequestSource.Test),
            route,
            currentState ?? NavigationState.Empty,
            Guid.NewGuid().ToString("N"));
    }

    private static NavigationPlan Plan(NavigationNode root)
    {
        var state = new NavigationState(
            new[] { new WindowNode("main", root) },
            "main");
        return new NavigationPlan(state);
    }

    private static NavigationState ModalState(StackNode root, params ModalNode[] modals)
    {
        return new NavigationState([new WindowNode("main", root, modals)], "main");
    }

    private static NavigationPlan Plan(WindowNode window)
    {
        return new NavigationPlan(new NavigationState(new[] { window }, window.Id));
    }

    private static readonly string[] WindowLifecycleEventNames =
    [
        "Created",
        "Activated",
        "Deactivated",
        "Stopped",
        "Resumed",
        "Destroying",
        "ModalPopped"
    ];

    private static int EventHandlerCount(Window window, string eventName)
    {
        for (var type = window.GetType(); type is not null; type = type.BaseType)
        {
            var field = type.GetField(eventName, BindingFlags.Instance | BindingFlags.NonPublic);
            if (field is null)
            {
                continue;
            }

            return field.GetValue(window) is MulticastDelegate handlers
                ? handlers.GetInvocationList().Length
                : 0;
        }

        throw new InvalidOperationException($"Window event backing field '{eventName}' was not found.");
    }

    private static StackNode Stack(string id, params RouteEntry[] entries)
    {
        return new StackNode(id, entries);
    }

    private static BranchHostNode StoreBranchHost(string selectedBranchId)
    {
        return new BranchHostNode(
            "store-branchHost",
            new[]
            {
                new NavigationBranch("home", "Home", Stack("home-stack", Entry("home"))),
                new NavigationBranch("catalog", "Catalog", Stack("catalog-stack", Entry("catalog"), Entry("product")))
            },
            selectedBranchId,
            "home");
    }

    private static RouteEntry Entry(string id)
    {
        return new RouteEntry(id, new TestPageRoute(id));
    }

    private static async Task<NavigationReconciliation> ReconcileAfterNativeMutationAsync(
        MauiNavigationPresenter presenter,
        Func<Task> nativeMutation)
    {
        var completion = new TaskCompletionSource<NavigationReconciliation>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        void OnReconciliationRequested(object? sender, NavigationReconciliationRequestedEventArgs args)
        {
            completion.TrySetResult(args.Reconciliation);
        }

        presenter.ReconciliationRequested += OnReconciliationRequested;

        try
        {
            await MainThread.InvokeOnMainThreadAsync(nativeMutation);
            return await completion.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            presenter.ReconciliationRequested -= OnReconciliationRequested;
        }
    }

    private static async Task ReleasePresentationPageAfterNativeMutationAsync(
        InstrumentedRoutePageFactory pageFactory,
        Page expectedPage,
        Func<Task> nativeMutation)
    {
        var completion = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);

        void OnPresentationPageReleased(Page page)
        {
            if (ReferenceEquals(page, expectedPage))
                completion.TrySetResult();
        }

        pageFactory.PresentationPageReleased += OnPresentationPageReleased;

        try
        {
            await nativeMutation();
            await completion.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            pageFactory.PresentationPageReleased -= OnPresentationPageReleased;
        }
    }

    private static MauiNativeTreeEpoch NativeTreeEpoch(MauiNavigationPresenter presenter)
    {
        FieldInfo field = typeof(MauiNavigationPresenter).GetField(
            "_nativeTreeEpoch",
            BindingFlags.Instance | BindingFlags.NonPublic) ??
            throw new InvalidOperationException("Native-tree epoch field was not found.");
        return Assert.IsType<MauiNativeTreeEpoch>(field.GetValue(presenter));
    }

    private static SemaphoreSlim PresentationOperationLock(MauiNavigationPresenter presenter)
    {
        FieldInfo field = typeof(MauiNavigationPresenter).GetField(
            "_presentationOperationLock",
            BindingFlags.Instance | BindingFlags.NonPublic) ??
            throw new InvalidOperationException("Presentation operation lock field was not found.");
        return Assert.IsType<SemaphoreSlim>(field.GetValue(presenter));
    }

    private sealed class TogglePresentationVerifier : IMauiPresentationVerifier
    {
        public bool Fail { get; set; }

        // Clears Fail after the first rejected verification, so a rollback can verify cleanly.
        public bool FailOnce { get; set; }

        public MauiPresentationVerificationMismatch? Verify(MauiPresentationVerificationContext context)
        {
            if (!Fail)
                return MauiPresentationVerifier.Instance.Verify(context);

            if (FailOnce)
                Fail = false;
            return new MauiPresentationVerificationMismatch("$.root", "valid", "invalid");
        }
    }

    private sealed class InterceptingMainThreadDispatcher : IMauiMainThreadDispatcher
    {
        public Func<Task>? BeforeNextInvocation { get; set; }

        public bool IsMainThread => BeforeNextInvocation is null && MainThread.IsMainThread;

        public Task InvokeAsync(Func<Task> callback) => MainThread.InvokeOnMainThreadAsync(async () =>
        {
            Func<Task>? beforeInvocation = BeforeNextInvocation;
            BeforeNextInvocation = null;
            if (beforeInvocation is not null)
                await beforeInvocation();
            await callback();
        });

        public Task<T> InvokeAsync<T>(Func<Task<T>> callback) => MainThread.InvokeOnMainThreadAsync(callback);

        public void BeginInvoke(Action callback) => MainThread.BeginInvokeOnMainThread(callback);
    }

    private sealed class ControlledMainThreadDispatcher : IMauiMainThreadDispatcher
    {
        private readonly Queue<Action> _callbacks = new();

        public bool IsMainThread => true;

        public int PendingCallbacks => _callbacks.Count;

        public Task InvokeAsync(Func<Task> callback) => callback();

        public Task<T> InvokeAsync<T>(Func<Task<T>> callback) => callback();

        public void BeginInvoke(Action callback) => _callbacks.Enqueue(callback);

        public void RunPendingCallbacks()
        {
            while (_callbacks.TryDequeue(out Action? callback))
                callback();
        }
    }


    private sealed class PresenterFixture
    {
        public PresenterFixture(
            Action<MauiRoutePageRegistry>? configurePages = null,
            Func<RouteEntry, Page>? createPage = null,
            Action<Page, RouteEntry, MauiRoutePageUpdateContext>? updatePage = null,
            IMauiNativeNavigationOperations? nativeOperations = null,
            Action<MauiRoutePresentationOptions>? configurePresentation = null,
            IMauiPresentationVerifier? presentationVerifier = null,
            IMauiMainThreadDispatcher? mainThreadDispatcher = null)
        {
            Diagnostics = new NavigationDiagnostics();
            Diagnostics.AddObserver(Observer);
            PresentationOptions = new MauiRoutePresentationOptions();
            configurePages?.Invoke(PresentationOptions.Pages);
            configurePresentation?.Invoke(PresentationOptions);
            Factory = new InstrumentedRoutePageFactory(createPage, updatePage);
            Presenter = new MauiNavigationPresenter(
                Factory,
                diagnostics: Diagnostics,
                presentationOptions: PresentationOptions,
                nativeOperations: nativeOperations,
                presentationVerifier: presentationVerifier,
                mainThreadDispatcher: mainThreadDispatcher);
        }

        public InstrumentedRoutePageFactory Factory { get; }

        public MauiRoutePresentationOptions PresentationOptions { get; }

        public RecordingNavigationDiagnosticObserver Observer { get; } = new();

        public NavigationDiagnostics Diagnostics { get; }

        public MauiNavigationPresenter Presenter { get; }

        public NavigationState PresenterState
        {
            get
            {
                return Presenter.CurrentPage is null
                    ? NavigationState.Empty
                    : new NavigationState(new[] { new WindowNode("main") }, "main");
            }
        }
    }

    private sealed class CountingNativeNavigationOperations : IMauiNativeNavigationOperations
    {
        public Action<Window>? ClearWindowPage { get; set; }

        public int StackPushCount { get; private set; }

        public int ModalPushCount { get; private set; }

        public Func<Task>? AfterStackChange { get; set; }

        public async Task PushAsync(NavigationPage navigationPage, Page page, bool animated)
        {
            StackPushCount++;
            await MauiNativeNavigationOperations.Instance.PushAsync(navigationPage, page, animated);
            await RunAfterStackChangeAsync();
        }

        public async Task<Page?> PopAsync(NavigationPage navigationPage, bool animated)
        {
            Page? removed = await MauiNativeNavigationOperations.Instance.PopAsync(navigationPage, animated);
            await RunAfterStackChangeAsync();
            return removed;
        }

        private async Task RunAfterStackChangeAsync()
        {
            if (AfterStackChange is { } afterStackChange)
            {
                AfterStackChange = null;
                await afterStackChange();
            }
        }

        public Func<Page, Page, Task>? AfterModalPush { get; set; }

        public async Task PushModalAsync(Page host, Page page, bool animated)
        {
            ModalPushCount++;
            await MauiNativeNavigationOperations.Instance.PushModalAsync(host, page, animated);
            if (AfterModalPush is { } afterModalPush)
                await afterModalPush(host, page);
        }

        public Task<Page?> PopModalAsync(Page host, bool animated) =>
            MauiNativeNavigationOperations.Instance.PopModalAsync(host, animated);

        public void InsertTab(TabbedPage tabbedPage, int index, Page page) =>
            MauiNativeNavigationOperations.Instance.InsertTab(tabbedPage, index, page);

        public void RemoveTab(TabbedPage tabbedPage, Page page) =>
            MauiNativeNavigationOperations.Instance.RemoveTab(tabbedPage, page);

        public void SetCurrentTab(TabbedPage tabbedPage, Page? page) =>
            MauiNativeNavigationOperations.Instance.SetCurrentTab(tabbedPage, page);

        public void SetFlyoutDetail(FlyoutPage flyoutPage, Page? page) =>
            MauiNativeNavigationOperations.Instance.SetFlyoutDetail(flyoutPage, page);

        public void SetFlyoutPresented(FlyoutPage flyoutPage, bool isPresented) =>
            MauiNativeNavigationOperations.Instance.SetFlyoutPresented(flyoutPage, isPresented);

        public void SetFlyoutBranches(
            MauiBranchFlyoutPage flyoutPage,
            IReadOnlyList<MauiFlyoutBranchPresentation> branches) =>
            MauiNativeNavigationOperations.Instance.SetFlyoutBranches(flyoutPage, branches);

        public void SetSelectedFlyoutBranch(MauiBranchFlyoutPage flyoutPage, string? branchId) =>
            MauiNativeNavigationOperations.Instance.SetSelectedFlyoutBranch(flyoutPage, branchId);

        public void SetWindowPage(Window window, Page? page)
        {
            if (page is null && ClearWindowPage is { } clear)
                clear(window);
            else
                MauiNativeNavigationOperations.Instance.SetWindowPage(window, page);
        }
    }

    private sealed class ThrowingReleaseRoutePageFactory : IMauiRoutePageFactory
    {
        public ValueTask<Page> CreatePageAsync(
            RouteEntry entry,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<Page>(new ContentPage { Title = entry.Id });

        public ValueTask<Page> CreatePresentationPageAsync(
            Type pageType,
            Page ownerRoutePage,
            bool inheritBindingContext,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public ValueTask UpdatePageAsync(
            Page page,
            RouteEntry entry,
            MauiRoutePageUpdateContext context,
            CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask ReleasePageAsync(Page page) =>
            ValueTask.FromException(new InvalidOperationException("Release failed before relinquishing resources."));

        public ValueTask ReleasePresentationPageAsync(Page page) =>
            ValueTask.FromException(new InvalidOperationException("Release failed before relinquishing resources."));

    }

    private sealed class ThrowingPlanner : IAppNavigationPlanner
    {
        public ValueTask<NavigationPlan> CreatePlanAsync(
            NavigationPlanningContext context,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException("Lifecycle registration tests do not execute navigation.");
        }
    }

    private sealed class RejectedPresentationShell : Shell
    {
    }

    private sealed class RejectedAttachedPresentationPage(PresentationScopeMarker marker) : ContentPage
    {
        public PresentationScopeMarker Marker { get; } = marker;
    }

    private sealed class PresentationScopeMarker : IDisposable
    {
        public int DisposeCount { get; private set; }

        public void Dispose()
        {
            DisposeCount++;
        }
    }

    private sealed class RecordingBranchHostFactory(
        MauiBranchHostPlacement supportedPlacements,
        Func<Page>? createHostPage = null)
        : IMauiBranchHostFactory
    {
        public MauiBranchHostPlacement SupportedPlacements => supportedPlacements;

        public List<RecordingBranchHost> CreatedHosts { get; } = [];

        public List<MauiBranchHostPlacement> CreationPlacements { get; } = [];

        public bool FailNextCommit { get; set; }

        public bool SubstituteBranchPages { get; set; }

        public ValueTask<IMauiBranchHost> CreateAsync(
            MauiBranchHostCreationContext context,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CreationPlacements.Add(context.Placement);
            var host = new RecordingBranchHost(() =>
            {
                if (!FailNextCommit)
                    return false;

                FailNextCommit = false;
                return true;
            }, createHostPage?.Invoke(), SubstituteBranchPages);
            CreatedHosts.Add(host);
            return ValueTask.FromResult<IMauiBranchHost>(host);
        }
    }

    private sealed class RecordingBranchHost : IMauiBranchHost
    {
        private readonly Func<bool> _shouldFailCommit;
        private IReadOnlyList<MauiBranchHostBranch> _branches = [];
        private bool _disposed;

        public RecordingBranchHost(
            Func<bool> shouldFailCommit,
            Page? page = null,
            bool substituteBranchPages = false)
        {
            _shouldFailCommit = shouldFailCommit;
            Page = page ?? new ContentPage();
            SubstituteBranchPages = substituteBranchPages;
        }

        public Page Page { get; }

        public IReadOnlyList<MauiBranchHostBranch> Branches
        {
            get
            {
                BranchesReadAfterDispose |= _disposed;
                return _branches;
            }
        }

        public bool BranchesReadAfterDispose { get; private set; }

        public int DisposeCount { get; private set; }

        private bool SubstituteBranchPages { get; }

        public List<MauiBranchHostPlacement> AppliedPlacements { get; } = [];

        public Action<RecordingBranchHost>? SelectionsDuringApply { get; set; }

        public string? SelectedBranchId { get; private set; }

        public Page? SelectedBranchPage => _branches.FirstOrDefault(branch =>
            StringComparer.Ordinal.Equals(branch.Id, SelectedBranchId))?.Page;

        public event EventHandler<MauiBranchHostSelectionChangedEventArgs>? SelectionChanged;

        public ValueTask<IMauiBranchHostUpdate> ApplyAsync(
            MauiBranchHostUpdateContext context,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            AppliedPlacements.Add(context.Placement);
            var previousBranches = _branches;
            string? previousSelected = SelectedBranchId;
            _branches = SubstituteBranchPages
                ? context.Branches.Select(SubstituteBranchPage).ToArray()
                : context.Branches.ToArray();
            SelectedBranchId = context.SelectedBranchId;
            foreach (MauiBranchHostBranch branch in _branches)
            {
                branch.Page.Title = branch.Title;
                MauiPresentationMetadata.SetBranchId(branch.Page, branch.Id);
            }

            SelectionsDuringApply?.Invoke(this);

            return ValueTask.FromResult<IMauiBranchHostUpdate>(
                new RecordingBranchHostUpdate(this, previousBranches, previousSelected, _shouldFailCommit()));
        }

        private static MauiBranchHostBranch SubstituteBranchPage(MauiBranchHostBranch branch)
        {
            Page replacement = branch.Page;
            if (branch.Page is NavigationPage navigationPage &&
                navigationPage.Navigation.NavigationStack.FirstOrDefault() is { } originalRoot)
            {
                var replacementRoot = new ContentPage();
                MauiPresentationMetadata.SetRouteEntryId(
                    replacementRoot,
                    MauiPresentationMetadata.GetRouteEntryId(originalRoot));
                replacement = new NavigationPage(replacementRoot);
                MauiPresentationMetadata.SetHostId(
                    replacement,
                    MauiPresentationMetadata.GetHostId(navigationPage));
            }

            return new MauiBranchHostBranch(branch.Id, branch.Title, replacement);
        }

        public void Select(string branchId)
        {
            if (_disposed || !_branches.Any(branch =>
                    StringComparer.Ordinal.Equals(branch.Id, branchId)))
                return;

            SelectedBranchId = branchId;
            SelectionChanged?.Invoke(this, new MauiBranchHostSelectionChangedEventArgs(branchId));
        }

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            _disposed = true;
            SelectionChanged = null;
            return ValueTask.CompletedTask;
        }

        private sealed class RecordingBranchHostUpdate(
            RecordingBranchHost host,
            IReadOnlyList<MauiBranchHostBranch> branches,
            string? selectedBranchId,
            bool failCommit) : IMauiBranchHostUpdate
        {
            private bool _completed;

            public ValueTask CommitAsync(CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (failCommit)
                    throw new InvalidOperationException("Synthetic branch-host commit failure.");

                _completed = true;
                return ValueTask.CompletedTask;
            }

            public ValueTask RollbackAsync(CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!_completed)
                {
                    host._branches = branches.ToArray();
                    host.SelectedBranchId = selectedBranchId;
                    _completed = true;
                }

                return ValueTask.CompletedTask;
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    public sealed class TestPresentationPage : ContentPage;
}
