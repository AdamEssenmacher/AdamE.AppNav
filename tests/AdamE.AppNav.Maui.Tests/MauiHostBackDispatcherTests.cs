using AdamE.AppNav.Back;
using AdamE.AppNav.Diagnostics;
using AdamE.AppNav.History;
using AdamE.AppNav.Navigation;
using AdamE.AppNav.Plans;
using AdamE.AppNav.Presentation;
using AdamE.AppNav.Requests;
using AdamE.AppNav.State;
using Microsoft.Extensions.Logging;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Controls;

namespace AdamE.AppNav.Maui.Tests;

public sealed class MauiHostBackDispatcherTests
{
    [Fact]
    public async Task PresentationPageIsPoppedBeforeLogicalBack()
    {
        var runtime = new RecordingRuntime();
        var presentation = new RecordingPresentationNavigator { PopResult = true };
        using var dispatcher = new MauiHostBackDispatcher(
            runtime,
            presentation,
            new RecordingPresentationState("main"),
            NavigationDiagnostics.None);

        MauiHostBackResult result = await dispatcher.BackAsync("main");

        Assert.Equal(MauiHostBackStatus.PresentationPagePopped, result.Status);
        Assert.Equal(1, presentation.PopCalls);
        Assert.Equal(0, runtime.BackCalls);
    }

    [Theory]
    [InlineData(BackNavigationStatus.Completed, MauiHostBackStatus.Completed)]
    [InlineData(BackNavigationStatus.Canceled, MauiHostBackStatus.Canceled)]
    [InlineData(BackNavigationStatus.Unhandled, MauiHostBackStatus.Unhandled)]
    public async Task LogicalBackResultIsMappedAndUsesHostSource(
        BackNavigationStatus coreStatus,
        MauiHostBackStatus expectedStatus)
    {
        var runtime = new RecordingRuntime { Result = CoreResult(coreStatus) };
        var presentation = new RecordingPresentationNavigator();
        using var dispatcher = new MauiHostBackDispatcher(
            runtime,
            presentation,
            new RecordingPresentationState("main"),
            NavigationDiagnostics.None);

        MauiHostBackResult result = await dispatcher.BackAsync("secondary");

        Assert.Equal(expectedStatus, result.Status);
        Assert.Equal("secondary", runtime.Request?.WindowId);
        Assert.Equal(BackNavigationSource.Host, runtime.Request?.Source);
        Assert.Equal(coreStatus == BackNavigationStatus.Completed, result.NavigationResult is not null);
    }

    [Fact]
    public async Task ExplicitDifferentWindowBypassesAttachedPresentationStack()
    {
        var runtime = new RecordingRuntime();
        var presentation = new RecordingPresentationNavigator { PopResult = true };
        using var dispatcher = new MauiHostBackDispatcher(
            runtime,
            presentation,
            new RecordingPresentationState("main"),
            NavigationDiagnostics.None);

        MauiHostBackResult result = await dispatcher.BackAsync("secondary");

        Assert.Equal(MauiHostBackStatus.Unhandled, result.Status);
        Assert.Equal(0, presentation.PopCalls);
        Assert.Equal(1, runtime.BackCalls);
        Assert.Equal("secondary", runtime.Request?.WindowId);
    }

    [Fact]
    public async Task TryBackCoalescesWhileQueuedOperationIsPending()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var presentation = new RecordingPresentationNavigator
        {
            OnPopAsync = async cancellationToken =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(cancellationToken);
                return false;
            }
        };
        var runtime = new RecordingRuntime();
        using var dispatcher = new MauiHostBackDispatcher(
            runtime,
            presentation,
            new RecordingPresentationState("main"),
            NavigationDiagnostics.None);

        Assert.True(dispatcher.TryBack("main"));
        await entered.Task;
        Assert.True(dispatcher.TryBack("main"));
        Assert.Equal(1, presentation.PopCalls);

        release.SetResult();
        await runtime.BackCalled.Task;
        Assert.Equal(1, runtime.BackCalls);
    }

    [Fact]
    public async Task TryBackInvokesUnhandledFallbackOnMainThread()
    {
        var fallback = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new RecordingRuntime { Result = BackNavigationResult.Unhandled };
        var presentation = new RecordingPresentationNavigator();
        using var dispatcher = new MauiHostBackDispatcher(
            runtime,
            presentation,
            new RecordingPresentationState("main"),
            NavigationDiagnostics.None);

        Assert.True(dispatcher.TryBack("main", () => fallback.TrySetResult(MainThread.IsMainThread)));

        Assert.True(await fallback.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task TryBackDoesNotInvokeFallbackWhenBackIsCanceled()
    {
        var fallbackCalled = false;
        var runtime = new RecordingRuntime { Result = BackNavigationResult.Canceled };
        var presentation = new RecordingPresentationNavigator();
        using var dispatcher = new MauiHostBackDispatcher(
            runtime,
            presentation,
            new RecordingPresentationState("main"),
            NavigationDiagnostics.None);

        Assert.True(dispatcher.TryBack("main", () => fallbackCalled = true));
        await runtime.BackCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Yield();

        Assert.False(fallbackCalled);
    }

    [Fact]
    public void TryBackRejectsDisposedDispatcherOrRuntime()
    {
        var runtime = new RecordingRuntime();
        var dispatcher = new MauiHostBackDispatcher(
            runtime,
            new RecordingPresentationNavigator(),
            new RecordingPresentationState("main"),
            NavigationDiagnostics.None);

        dispatcher.Dispose();
        Assert.False(dispatcher.TryBack());

        runtime = new RecordingRuntime { IsDisposed = true };
        using var runtimeDisposedDispatcher = new MauiHostBackDispatcher(
            runtime,
            new RecordingPresentationNavigator(),
            new RecordingPresentationState("main"),
            NavigationDiagnostics.None);
        Assert.False(runtimeDisposedDispatcher.TryBack());
    }

    [Theory]
    [InlineData(NavigationDiagnosticDataMode.Full, false, true)]
    [InlineData(NavigationDiagnosticDataMode.Safe, false, false)]
    [InlineData(NavigationDiagnosticDataMode.Full, true, false)]
    public async Task QueuedFailureIsObservedAndLogsExceptionOnlyInUnredactedFullMode(
        NavigationDiagnosticDataMode dataMode,
        bool useRedactor,
        bool logsException)
    {
        var logger = new RecordingLogger();
        var diagnostics = new NavigationDiagnostics(
            logger,
            new NavigationDiagnosticsOptions { DataMode = dataMode },
            useRedactor ? new PassThroughRedactor() : null);
        var failed = new TaskCompletionSource<NavigationDiagnosticEvent>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        diagnostics.EventWritten += (_, diagnosticEvent) =>
        {
            if (diagnosticEvent.Kind == NavigationDiagnosticEventKind.BackFailed)
                failed.TrySetResult(diagnosticEvent);
        };
        var failure = new InvalidOperationException("failed", new Exception("inner failure"));
        var presentation = new RecordingPresentationNavigator { OnPopAsync = _ => throw failure };
        using var dispatcher = new MauiHostBackDispatcher(
            new RecordingRuntime(),
            presentation,
            new RecordingPresentationState("main"),
            diagnostics);

        Assert.True(dispatcher.TryBack());

        NavigationDiagnosticEvent diagnosticEvent = await failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(typeof(InvalidOperationException).FullName,
            diagnosticEvent.Data[NavigationDiagnosticDataKeys.ExceptionType]);
        Assert.DoesNotContain(diagnosticEvent.Data.Values, value => value is Exception);
        Exception? loggedException = Assert.Single(logger.Exceptions);
        Assert.Same(logsException ? failure : null, loggedException);
        if (logsException)
            Assert.False(string.IsNullOrEmpty(loggedException?.StackTrace));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void TryBackSuppressesCancellationOrDisposalDuringShutdown(bool shuttingDown, bool disposedException)
    {
        var logger = new RecordingLogger();
        var diagnostics = new NavigationDiagnostics(logger);
        var events = new List<NavigationDiagnosticEvent>();
        diagnostics.EventWritten += (_, diagnosticEvent) => events.Add(diagnosticEvent);
        Exception backFailure = disposedException
            ? new ObjectDisposedException("RouterNavigator")
            : new OperationCanceledException(new CancellationToken(canceled: true));
        var runtime = new RecordingRuntime();
        runtime.OnBack = () =>
        {
            // Model Back observing navigator shutdown before the runtime publishes disposal.
            runtime.ShuttingDown = shuttingDown;
            throw backFailure;
        };
        using var dispatcher = new MauiHostBackDispatcher(
            runtime,
            new RecordingPresentationNavigator(),
            new RecordingPresentationState("main"),
            diagnostics);
        var fallbackCalled = false;

        Assert.True(dispatcher.TryBack("main", () => fallbackCalled = true));

        Assert.Equal(1, runtime.BackCalls);
        Assert.False(runtime.IsDisposed);
        Assert.False(fallbackCalled);
        if (shuttingDown)
        {
            Assert.Empty(events);
            Assert.Empty(logger.Exceptions);
        }
        else
        {
            NavigationDiagnosticEvent failure = Assert.Single(events);
            Assert.Equal(NavigationDiagnosticEventKind.BackFailed, failure.Kind);
            Assert.Equal(LogLevel.Error, failure.Severity);
            Assert.Equal(backFailure.GetType().FullName, failure.Data[NavigationDiagnosticDataKeys.ExceptionType]);
            Assert.Single(logger.Exceptions);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RuntimeWaitsForNavigatorToAcceptOrRejectShutdown(bool acceptShutdown)
    {
        var navigator = new RecordingRuntime();
        var presenter = new MauiNavigationPresenter(new InstrumentedRoutePageFactory());
        var runtime = new AppNavRuntime(navigator, presenter);
        Task<bool>? shutdownStarted = null;
        navigator.OnDisposeAsync = () =>
        {
            Assert.False(runtime.IsDisposed);
            shutdownStarted = runtime.IsShuttingDownAsync().AsTask();
            Assert.False(shutdownStarted.IsCompleted);
            if (!acceptShutdown)
                throw new InvalidOperationException("The navigator rejected shutdown.");
        };

        if (acceptShutdown)
            await runtime.DisposeAsync();
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.DisposeAsync().AsTask());

        Assert.NotNull(shutdownStarted);
        Assert.Equal(acceptShutdown, await shutdownStarted.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(acceptShutdown, runtime.IsDisposed);

        if (!acceptShutdown)
        {
            navigator.OnDisposeAsync = null;
            await runtime.DisposeAsync();
        }
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<Exception?> Exceptions { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Exceptions.Add(exception);
        }
    }

    private sealed class PassThroughRedactor : INavigationDiagnosticRedactor
    {
        public NavigationDiagnosticEvent Redact(NavigationDiagnosticEvent diagnosticEvent) => diagnosticEvent;
    }

    private static BackNavigationResult CoreResult(BackNavigationStatus status)
    {
        if (status == BackNavigationStatus.Canceled)
            return BackNavigationResult.Canceled;
        if (status == BackNavigationStatus.Unhandled)
            return BackNavigationResult.Unhandled;

        var route = new TestPageRoute("completed");
        var state = new NavigationState(
            [new WindowNode("main", new StackNode("stack", [new RouteEntry("route", route)]))],
            "main");
        var plan = new NavigationPlan(state, NavigationPlanKind.Back);
        return BackNavigationResult.CompletedBy(new NavigationResult(route, plan, state, true));
    }

    private sealed class RecordingPresentationNavigator : IMauiRoutePresentationNavigator
    {
        public bool PopResult { get; init; }

        public Func<CancellationToken, ValueTask<bool>>? OnPopAsync { get; init; }

        public int PopCalls { get; private set; }

        public ValueTask PushAsync<TPage>(
            string key,
            MauiRoutePresentationPageOptions? options = null,
            CancellationToken cancellationToken = default)
            where TPage : Microsoft.Maui.Controls.Page => throw new NotSupportedException();

        public ValueTask<bool> PopAsync(
            bool animated = true,
            CancellationToken cancellationToken = default)
        {
            PopCalls++;
            return OnPopAsync?.Invoke(cancellationToken) ?? ValueTask.FromResult(PopResult);
        }
    }

    private sealed class RecordingPresentationState(string? attachedWindowId) : IMauiPresentationState
    {
        event EventHandler<Page?>? IMauiPresentationState.RootPageChanged
        {
            add { }
            remove { }
        }

        public Window? AttachedWindow => null;

        public string? AttachedWindowId => attachedWindowId;

        public Page? RootPage => null;

        public Page? GetTopPresentedPage() => null;

        public bool IsModalPresented(Page page) => false;
    }

    private sealed class RecordingRuntime : IAppNavRuntime
    {
        public bool IsDisposed { get; set; }

        public bool ShuttingDown { get; set; }

        public ValueTask<bool> IsShuttingDownAsync() => ValueTask.FromResult(ShuttingDown);

        public Action? OnBack { get; set; }

        public Action? OnDisposeAsync { get; set; }

        public BackNavigationResult Result { get; init; } = BackNavigationResult.Unhandled;

        public BackNavigationRequest? Request { get; private set; }

        public int BackCalls { get; private set; }

        public TaskCompletionSource BackCalled { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public NavigationState CurrentState => NavigationState.Empty;

        public NavigationHistory History => NavigationHistory.Empty;

        public ValueTask<BackNavigationResult> BackAsync(
            BackNavigationRequest request,
            CancellationToken cancellationToken = default)
        {
            Request = request;
            BackCalls++;
            BackCalled.TrySetResult();
            OnBack?.Invoke();
            return ValueTask.FromResult(Result);
        }

        public ValueTask<BackNavigationResult> BackAsync(
            string? windowId = null,
            CancellationToken cancellationToken = default) =>
            BackAsync(new BackNavigationRequest(windowId), cancellationToken);

        public ValueTask<NavigationResult> NavigateAsync(
            RouterNavigationRequest request,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask RefreshPresentationAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<NavigationResult> ReconcileAsync(
            NavigationReconciliation reconciliation,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask AttachWindowAsync(
            Microsoft.Maui.Controls.Window window,
            string windowId,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public void Dispose() => IsDisposed = true;

        public ValueTask DisposeAsync()
        {
            OnDisposeAsync?.Invoke();
            IsDisposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
