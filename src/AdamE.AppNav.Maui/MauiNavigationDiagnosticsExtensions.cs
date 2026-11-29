using AdamE.AppNav.Diagnostics;
using Microsoft.Extensions.Logging;

namespace AdamE.AppNav.Maui;

internal static class MauiNavigationDiagnosticsExtensions
{
    public static void WriteFailure(
        this NavigationDiagnostics diagnostics,
        NavigationDiagnosticEventKind kind,
        string operationId,
        string message,
        Exception exception,
        Dictionary<string, object?>? data = null,
        bool includeExceptionMessage = false,
        LogLevel? severity = null,
        NavigationDiagnosticPhase? phase = null,
        bool hasExceptionMetadata = true)
    {
        data ??= new Dictionary<string, object?>();
        data[NavigationDiagnosticDataKeys.ExceptionType] = hasExceptionMetadata ? exception.GetType().FullName : null;
        if (includeExceptionMessage)
            data[NavigationDiagnosticDataKeys.ExceptionMessage] = hasExceptionMetadata ? exception.Message : null;

        diagnostics.WriteWithException(kind, operationId, message, data, exception, severity, phase);
    }
}
