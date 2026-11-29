using AdamE.AppNav.History;
using AdamE.AppNav.Back;
using AdamE.AppNav.Navigation;
using AdamE.AppNav.Presentation;
using AdamE.AppNav.Requests;
using AdamE.AppNav.State;
using Microsoft.Maui.Controls;
using System.Runtime.ExceptionServices;

namespace AdamE.AppNav.Maui;

internal interface IMauiWindowAttachment
{
    ValueTask AttachWindowAsync(
        Window window,
        string windowId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether the destroyed host left logical presentation state for <paramref name="windowId"/>.
    /// </summary>
    bool IsAwaitingReplacement(string windowId);

    /// <summary>
    /// Observes the managed window on the main thread and reports whether it needs another Created event.
    /// </summary>
    bool ObserveWindowAndCheckForRecreation(Window window);
}

internal interface IAppNavRuntime : IRouterNavigator
{
    bool IsDisposed { get; }

    ValueTask AttachWindowAsync(
        Window window,
        string windowId,
        CancellationToken cancellationToken = default);
}

internal sealed class AppNavRuntime(
    IRouterNavigator navigator,
    MauiNavigationPresenter presenter)
    : IAppNavRuntime, IMauiWindowAttachment
{
    private int _disposed;

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public NavigationState CurrentState => navigator.CurrentState;

    public NavigationHistory History => navigator.History;

    public ValueTask<NavigationResult> NavigateAsync(
        RouterNavigationRequest request,
        CancellationToken cancellationToken = default)
    {
        return navigator.NavigateAsync(request, cancellationToken);
    }

    public ValueTask<BackNavigationResult> BackAsync(
        string? windowId = null,
        CancellationToken cancellationToken = default)
    {
        return navigator.BackAsync(windowId, cancellationToken);
    }

    public ValueTask<BackNavigationResult> BackAsync(
        BackNavigationRequest request,
        CancellationToken cancellationToken = default)
    {
        return navigator.BackAsync(request, cancellationToken);
    }

    public ValueTask<NavigationResult> ReconcileAsync(
        NavigationReconciliation reconciliation,
        CancellationToken cancellationToken = default)
    {
        return navigator.ReconcileAsync(reconciliation, cancellationToken);
    }

    public ValueTask RefreshPresentationAsync(CancellationToken cancellationToken = default)
    {
        return navigator.RefreshPresentationAsync(cancellationToken);
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _disposed, 1);
        try
        {
            navigator.Dispose();
        }
        finally
        {
            _ = presenter.StartShutdown();
        }
    }

    public async ValueTask DisposeAsync()
    {
        // Core rejects reentrant disposal synchronously, before the runtime or presenter starts shutdown.
        ValueTask navigatorShutdown = navigator.DisposeAsync();
        Interlocked.Exchange(ref _disposed, 1);
        Task presenterShutdown = presenter.StartShutdown();
        Exception? navigatorFailure = null;
        try
        {
            await navigatorShutdown.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            navigatorFailure = ex;
        }

        try
        {
            await presenterShutdown.ConfigureAwait(false);
        }
        catch (Exception presenterFailure) when (navigatorFailure is not null)
        {
            throw new AggregateException(navigatorFailure, presenterFailure);
        }

        if (navigatorFailure is not null)
            ExceptionDispatchInfo.Capture(navigatorFailure).Throw();
    }

    public ValueTask AttachWindowAsync(
        Window window,
        string windowId,
        CancellationToken cancellationToken = default)
    {
        return presenter.AttachWindowAsync(window, windowId, cancellationToken);
    }

    public bool IsAwaitingReplacement(string windowId) => presenter.IsAwaitingReplacement(windowId);

    public bool ObserveWindowAndCheckForRecreation(Window window) =>
        presenter.ObserveWindowAndCheckForRecreation(window);
}
