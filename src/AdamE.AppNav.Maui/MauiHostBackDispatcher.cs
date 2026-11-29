using AdamE.AppNav.Back;
using AdamE.AppNav.Diagnostics;
using AdamE.AppNav.Navigation;
using Microsoft.Extensions.Logging;
using Microsoft.Maui.ApplicationModel;

namespace AdamE.AppNav.Maui;

internal sealed class MauiHostBackDispatcher(
    IAppNavRuntime runtime,
    IMauiRoutePresentationNavigator presentationNavigator,
    IMauiPresentationState presentationState,
    NavigationDiagnostics diagnostics)
    : IMauiHostBackDispatcher, IDisposable
{
    private readonly Lock _gate = new();
    private bool _queuedBackPending;
    private bool _disposed;

    public async ValueTask<MauiHostBackResult> BackAsync(
        string? windowId = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfUnavailable();

        bool targetsAttachedWindow = string.IsNullOrWhiteSpace(windowId) ||
            StringComparer.Ordinal.Equals(windowId, presentationState.AttachedWindowId);
        if (targetsAttachedWindow &&
            await presentationNavigator.PopAsync(cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            return MauiHostBackResult.PresentationPagePopped;
        }

        BackNavigationResult result = await runtime.BackAsync(
            new BackNavigationRequest(windowId, BackNavigationSource.Host),
            cancellationToken).ConfigureAwait(false);

        return result.Status switch
        {
            BackNavigationStatus.Completed => MauiHostBackResult.CompletedBy(result.NavigationResult!),
            BackNavigationStatus.Canceled => MauiHostBackResult.Canceled,
            BackNavigationStatus.Unhandled => MauiHostBackResult.Unhandled,
            _ => throw new InvalidOperationException($"Unknown back-navigation status '{result.Status}'.")
        };
    }

    public bool TryBack(string? windowId = null, Action? onUnhandled = null)
    {
        lock (_gate)
        {
            if (_disposed || runtime.IsDisposed)
                return false;
            if (_queuedBackPending)
                return true;

            _queuedBackPending = true;
        }

        _ = ObserveQueuedBackAsync(windowId, onUnhandled);
        return true;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
        }
    }

    private async Task ObserveQueuedBackAsync(string? windowId, Action? onUnhandled)
    {
        try
        {
            MauiHostBackResult result;
            try
            {
                result = await BackAsync(windowId).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                if (await runtime.IsShuttingDownAsync().ConfigureAwait(false))
                    return;

                throw;
            }

            if (result.Status == MauiHostBackStatus.Unhandled && onUnhandled is not null)
                await MainThread.InvokeOnMainThreadAsync(onUnhandled);
        }
        catch (Exception ex)
        {
            diagnostics.WriteFailure(
                NavigationDiagnosticEventKind.BackFailed,
                Guid.NewGuid().ToString("N"),
                "Queued MAUI host Back failed.",
                ex,
                includeExceptionMessage: true,
                severity: LogLevel.Error);
        }
        finally
        {
            lock (_gate)
            {
                _queuedBackPending = false;
            }
        }
    }

    private void ThrowIfUnavailable()
    {
        lock (_gate)
        {
            if (_disposed || runtime.IsDisposed)
                throw new ObjectDisposedException(nameof(MauiHostBackDispatcher));
        }
    }
}
