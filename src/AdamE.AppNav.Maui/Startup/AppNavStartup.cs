using AdamE.AppNav.Diagnostics;
using AdamE.AppNav.Maui.AppLinks;
using AdamE.AppNav.Navigation;
using AdamE.AppNav.Requests;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Controls;

namespace AdamE.AppNav.Maui;

public interface IAppNavStartupService
{
    /// <summary>
    /// Schedules observed AppNav startup for the supplied MAUI window.
    /// </summary>
    void Start(Window window, string windowId);

#pragma warning disable RS0026 // The default-window and explicit-window advanced coordination overloads are intentional.
    /// <summary>
    /// Runs AppNav startup for the default window ID and returns its result.
    /// </summary>
    /// <remarks>
    /// Call <see cref="Start"/> from <c>CreateWindow</c>. If MAUI reuses a destroyed
    /// window, call this method after the window raises its next <see cref="Window.Created"/> event.
    /// This method does not wait for that event.
    /// </remarks>
    ValueTask<AppNavStartupResult> StartAsync(
        Window window,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs AppNav startup for the specified window ID and returns its result.
    /// </summary>
    /// <remarks>
    /// Call <see cref="Start"/> from <c>CreateWindow</c>. If MAUI reuses a destroyed
    /// window, call this method after the window raises its next <see cref="Window.Created"/> event.
    /// This method does not wait for that event.
    /// </remarks>
    ValueTask<AppNavStartupResult> StartAsync(
        Window window,
        string windowId,
        CancellationToken cancellationToken = default);
#pragma warning restore RS0026
}

public sealed class AppNavStartupOptions
{
    public string WindowId { get; set; } = "main";

    public TimeSpan AppLinkGracePeriod { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Creates the typed startup fallback route when startup continues without a successful app-link navigation.
    /// Startup reports pending deferred requests through diagnostics and still evaluates the fallback.
    /// The route is wrapped in an in-app, canonical request for the startup window.
    /// </summary>
    public Func<IServiceProvider, CancellationToken, ValueTask<AppRoute?>>? FallbackRouteFactory { get; set; }

    /// <summary>
    /// Creates a complete fallback request envelope for advanced startup coordination.
    /// </summary>
    public Func<IServiceProvider, CancellationToken, ValueTask<RouterNavigationRequest?>>? FallbackRequestFactory { get; set; }

    /// <summary>
    /// Handles a failure from <see cref="IAppNavStartupService.Start"/> on the UI thread.
    /// Receives the window, window ID, and original exception. When unset, startup displays
    /// a generic error page if the window is still showing its original page.
    /// </summary>
    public Action<Window, string, Exception>? OnStartupFailed { get; set; }
}

public enum AppNavStartupOutcome
{
    /// <summary>
    /// Legacy value recorded by the built-in startup service in the
    /// <see cref="NavigationDiagnosticEventKind.StartupAppLinkPending"/> diagnostic event.
    /// The service awaits buffered app-link dispatch before returning its startup result.
    /// </summary>
    AppLinkPending,
    FallbackNavigated,
    NoNavigation,
    Failed,
    AppLinkNavigated = 4
}

public sealed record AppNavStartupResult(
    AppNavStartupOutcome Outcome,
    NavigationResult? FallbackNavigationResult = null,
    Exception? Exception = null)
{
    public bool Succeeded => Outcome != AppNavStartupOutcome.Failed;
}

internal sealed class AppNavStartupService : IAppNavStartupService
{
    private readonly IRouterNavigator _navigator;
    private readonly IMauiWindowAttachment _windowAttachment;
    private readonly MauiExternalNavigationDispatcher _externalNavigationDispatcher;
    private readonly AppNavStartupOptions _options;
    private readonly IServiceProvider _services;
    private readonly NavigationDiagnostics _diagnostics;

    public AppNavStartupService(
        IRouterNavigator navigator,
        IMauiWindowAttachment windowAttachment,
        MauiExternalNavigationDispatcher externalNavigationDispatcher,
        AppNavStartupOptions options,
        IServiceProvider services,
        NavigationDiagnostics? diagnostics = null)
    {
        _navigator = navigator ?? throw new ArgumentNullException(nameof(navigator));
        _windowAttachment = windowAttachment ?? throw new ArgumentNullException(nameof(windowAttachment));
        _externalNavigationDispatcher = externalNavigationDispatcher ?? throw new ArgumentNullException(nameof(externalNavigationDispatcher));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _diagnostics = diagnostics ?? NavigationDiagnostics.None;

        if (_options.AppLinkGracePeriod < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "AppLinkGracePeriod cannot be negative.");
        }

        if (_options.FallbackRouteFactory is not null && _options.FallbackRequestFactory is not null)
        {
            throw new InvalidOperationException(
                $"{nameof(AppNavStartupOptions.FallbackRouteFactory)} and " +
                $"{nameof(AppNavStartupOptions.FallbackRequestFactory)} are mutually exclusive.");
        }
    }

    public void Start(Window window, string windowId)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentException.ThrowIfNullOrWhiteSpace(windowId);

        Page? initialPage = null;
        _ = ObserveScheduledStartAsync(
            window, windowId, () => MainThread.InvokeOnMainThreadAsync(ScheduleStartAsync), () => initialPage);

        async Task<AppNavStartupResult?> ScheduleStartAsync()
        {
            initialPage = window.Page;
            // CreateWindow runs before MAUI installs the new native handler. A reused window may
            // still reference the previous handler, so wait for its next Created event as well.
            if (_windowAttachment.ObserveWindowAndCheckForRecreation(window) ||
                (window.Handler is null && _windowAttachment.IsAwaitingReplacement(windowId)))
            {
                window.Created += OnCreated;
                return null;
            }

            return await RunStartupAsync();
        }

        async Task<AppNavStartupResult?> RunStartupAsync() => await StartAsync(window, windowId);

        void OnCreated(object? sender, EventArgs args)
        {
            window.Created -= OnCreated;
            _ = ObserveScheduledStartAsync(window, windowId, RunStartupAsync, () => initialPage);
        }
    }

    public ValueTask<AppNavStartupResult> StartAsync(
        Window window,
        CancellationToken cancellationToken = default)
    {
        return StartAsync(window, _options.WindowId, cancellationToken);
    }

    public async ValueTask<AppNavStartupResult> StartAsync(
        Window window,
        string windowId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentException.ThrowIfNullOrWhiteSpace(windowId);

        if (MainThread.IsMainThread)
        {
            return await StartOnMainThreadAsync(window, windowId, cancellationToken).ConfigureAwait(false);
        }

        return await MainThread
            .InvokeOnMainThreadAsync(() => StartOnMainThreadAsync(window, windowId, cancellationToken))
            .ConfigureAwait(false);
    }

    private async Task<AppNavStartupResult> StartOnMainThreadAsync(
        Window window,
        string windowId,
        CancellationToken cancellationToken)
    {
        _windowAttachment.ObserveWindowAndCheckForRecreation(window);
        var operationId = Guid.NewGuid().ToString("N");
        var attached = false;
        bool replacingWindow = _windowAttachment.IsAwaitingReplacement(windowId);

        _diagnostics.Write(
            NavigationDiagnosticEventKind.StartupStarted,
            operationId,
            "AppNav startup started.",
            StartupData(windowId));

        try
        {
            MauiExternalNavigationPendingEpoch? pendingAppLinkEpoch = await _externalNavigationDispatcher
                .WaitForPendingEpochAsync(_options.AppLinkGracePeriod, cancellationToken);

            if (pendingAppLinkEpoch is not null)
            {
                _diagnostics.Write(
                    NavigationDiagnosticEventKind.StartupAppLinkPending,
                    operationId,
                    "A buffered app-link request is pending; startup will observe its dispatch outcome.",
                    StartupData(
                        windowId,
                        (NavigationDiagnosticDataKeys.StartupOutcome, AppNavStartupOutcome.AppLinkPending.ToString())));

                attached = await AttachAsync(window, windowId, attached, cancellationToken);
                MauiExternalNavigationPendingEpochOutcome appLinkOutcome = await pendingAppLinkEpoch
                    .Completion
                    .WaitAsync(cancellationToken);
                if (appLinkOutcome == MauiExternalNavigationPendingEpochOutcome.Navigated)
                {
                    return Complete(operationId, windowId, AppNavStartupOutcome.AppLinkNavigated);
                }
            }

            var hasDeferredRequests = false;
            if (_services.GetService(typeof(IDeferredNavigationRequestStore)) is IDeferredNavigationRequestStore deferredRequestStore)
            {
                hasDeferredRequests = await HasDeferredRequestsOrRecoverAsync(
                    deferredRequestStore,
                    operationId,
                    windowId,
                    cancellationToken).ConfigureAwait(continueOnCapturedContext: true);

                if (hasDeferredRequests)
                {
                    _diagnostics.Write(
                        NavigationDiagnosticEventKind.StartupDeferredRequestPending,
                        operationId,
                        "A deferred protected navigation request is pending.",
                        StartupData(
                            windowId,
                            (NavigationDiagnosticDataKeys.StartupDeferredRequestPending, true)));
                }
            }

            // A replacement resumes the existing route. A freshly seeded navigator still needs its startup policy.
            if (replacingWindow && _navigator.CurrentState.FindWindow(windowId) is not null)
            {
                attached = await AttachAsync(window, windowId, attached, cancellationToken);
                return Complete(
                    operationId,
                    windowId,
                    AppNavStartupOutcome.NoNavigation);
            }

            RouterNavigationRequest? fallbackRequest = await CreateFallbackRequestAsync(
                windowId,
                cancellationToken);
            if (fallbackRequest is not null)
            {
                var fallbackResult = await _navigator
                    .NavigateAsync(fallbackRequest, cancellationToken);

                _diagnostics.Write(
                    NavigationDiagnosticEventKind.StartupFallbackNavigated,
                    operationId,
                    "Startup fallback navigation completed.",
                    StartupData(
                        windowId,
                        (NavigationDiagnosticDataKeys.StartupOutcome, AppNavStartupOutcome.FallbackNavigated.ToString()),
                        (NavigationDiagnosticDataKeys.RequestSource, fallbackRequest.Source.ToString()),
                        (NavigationDiagnosticDataKeys.Uri, fallbackRequest.Uri?.ToString())));

                attached = await AttachAsync(window, windowId, attached, cancellationToken);
                return Complete(
                    operationId,
                    windowId,
                    AppNavStartupOutcome.FallbackNavigated,
                    fallbackResult);
            }

            attached = await AttachAsync(window, windowId, attached, cancellationToken);
            return Complete(
                operationId,
                windowId,
                AppNavStartupOutcome.NoNavigation);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            attached = await TryAttachAsync(window, windowId, attached);

            _diagnostics.WriteFailure(
                NavigationDiagnosticEventKind.StartupFailed,
                operationId,
                "AppNav startup failed.",
                ex,
                StartupData(
                    windowId,
                    (NavigationDiagnosticDataKeys.StartupOutcome, AppNavStartupOutcome.Failed.ToString())),
                includeExceptionMessage: true);

            return new AppNavStartupResult(
                AppNavStartupOutcome.Failed,
                FallbackNavigationResult: null,
                ex);
        }
    }

    private async Task ObserveScheduledStartAsync(
        Window window,
        string windowId,
        Func<Task<AppNavStartupResult?>> startAsync,
        Func<Page?> getInitialPage)
    {
        Exception? failure;
        try
        {
            AppNavStartupResult? result = await startAsync().ConfigureAwait(false);
            failure = result is { Outcome: AppNavStartupOutcome.Failed } ? result.Exception : null;
        }
        catch (Exception ex)
        {
            WriteScheduledStartupFailure(windowId, "Scheduled AppNav startup failed.", ex);
            failure = ex;
        }

        if (failure is null)
            return;

        try
        {
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                if (_options.OnStartupFailed is { } handler)
                {
                    handler(window, windowId, failure);
                }
                else if (ReferenceEquals(window.Page, getInitialPage()))
                {
                    window.Page = new ContentPage
                    {
                        Padding = 24,
                        Content = new Label
                        {
                            Text = "The app couldn't start.",
                            HorizontalTextAlignment = TextAlignment.Center,
                            VerticalOptions = LayoutOptions.Center
                        }
                    };
                }
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            WriteScheduledStartupFailure(windowId, "AppNav startup failure handling failed.", ex);
        }
    }

    private void WriteScheduledStartupFailure(string windowId, string message, Exception exception)
    {
        _diagnostics.WriteFailure(
            NavigationDiagnosticEventKind.StartupFailed,
            Guid.NewGuid().ToString("N"),
            message,
            exception,
            StartupData(
                windowId,
                (NavigationDiagnosticDataKeys.StartupOutcome, AppNavStartupOutcome.Failed.ToString())),
            includeExceptionMessage: true);
    }

    private async ValueTask<RouterNavigationRequest?> CreateFallbackRequestAsync(
        string windowId,
        CancellationToken cancellationToken)
    {
        if (_options.FallbackRouteFactory is not null)
        {
            AppRoute? route = await _options.FallbackRouteFactory(_services, cancellationToken);
            return route is null
                ? null
                : RouterNavigationRequest.FromRoute(
                    route,
                    NavigationRequestSource.InAppCommand,
                    windowId,
                    disposition: RouterNavigationDisposition.Canonical);
        }

        return _options.FallbackRequestFactory is null
            ? null
            : await _options.FallbackRequestFactory(_services, cancellationToken);
    }

    private async Task<bool> HasDeferredRequestsOrRecoverAsync(
        IDeferredNavigationRequestStore store,
        string operationId,
        string windowId,
        CancellationToken cancellationToken)
    {
        try
        {
            return await store.HasDeferredRequestsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (UnsupportedDeferredNavigationRequestSchemaException ex)
        {
            try
            {
                await store.ClearAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception clearException) when (clearException is not OperationCanceledException)
            {
                throw new InvalidOperationException(
                    "Deferred navigation request store could not be cleared after invalid persisted data was detected.",
                    clearException);
            }

            _diagnostics.WriteFailure(
                NavigationDiagnosticEventKind.StartupStarted,
                operationId,
                "Invalid deferred navigation request store was cleared; startup will continue.",
                ex,
                StartupData(
                    windowId,
                    (NavigationDiagnosticDataKeys.StartupDeferredRequestPending, false)),
                includeExceptionMessage: true);

            return false;
        }
    }

    private AppNavStartupResult Complete(
        string operationId,
        string windowId,
        AppNavStartupOutcome outcome,
        NavigationResult? fallbackNavigationResult = null)
    {
        _diagnostics.Write(
            NavigationDiagnosticEventKind.StartupCompleted,
            operationId,
            $"AppNav startup completed with outcome '{outcome}'.",
            StartupData(
                windowId,
                (NavigationDiagnosticDataKeys.StartupOutcome, outcome.ToString())));

        return new AppNavStartupResult(
            outcome,
            fallbackNavigationResult,
            Exception: null);
    }

    private async ValueTask<bool> AttachAsync(
        Window window,
        string windowId,
        bool attached,
        CancellationToken cancellationToken)
    {
        if (attached)
            return true;

        await _windowAttachment.AttachWindowAsync(window, windowId, cancellationToken);
        return true;
    }

    private async ValueTask<bool> TryAttachAsync(Window window, string windowId, bool attached)
    {
        if (attached)
        {
            return true;
        }

        try
        {
            return await AttachAsync(window, windowId, attached, CancellationToken.None);
        }
        catch
        {
            // The original startup failure remains the actionable failure.
            return false;
        }
    }

    private Dictionary<string, object?> StartupData(
        string windowId,
        params (string Key, object? Value)[] values)
    {
        var data = new Dictionary<string, object?>
        {
            [NavigationDiagnosticDataKeys.WindowId] = windowId,
            [NavigationDiagnosticDataKeys.AppLinkGraceMs] = _options.AppLinkGracePeriod.TotalMilliseconds
        };

        foreach (var (key, value) in values)
        {
            data[key] = value;
        }

        return data;
    }
}
